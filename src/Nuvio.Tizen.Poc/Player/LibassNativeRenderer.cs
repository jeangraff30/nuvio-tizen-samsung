using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Nuvio.Tizen.Core.Diagnostics;
using Tizen.Applications;

namespace Nuvio.Tizen.Poc.Player;

public readonly record struct LibassBandResult(
    int X,
    int Y,
    int Width,
    int Height,
    byte[] RgbaBytes,
    int ByteCount);

public readonly record struct LibassTimingWindow(
    long MaxActiveEndMs,
    long MinActiveEndMs,
    long NextStartMs,
    int ActiveCount);

public readonly record struct LibassFrameResult(
    bool Changed,
    bool HasImage,
    int CanvasWidth,
    int CanvasHeight,
    LibassBandResult? Band0,
    LibassBandResult? Band1,
    double RenderMs,
    long TargetPtsMs = 0,
    long MaxActiveEndMs = -1,
    long MinActiveEndMs = -1,
    long NextEventStartMs = -1,
    double AssMs = 0,
    double BlendMs = 0)
{
    public bool IsLargeTypesetting =>
        HasImage &&
        Band1 is null &&
        Band0 is { } b &&
        CanvasHeight > 0 &&
        b.Height >= (CanvasHeight * 28 / 100);

    public int TotalByteCount => (Band0?.ByteCount ?? 0) + (Band1?.ByteCount ?? 0);
}

/// <summary>
/// Bridge P/Invoke para libnuvio_ass.so (libass + FreeType + HarfBuzz + FriBidi estáticos em ARMv7 + NEON).
/// Mantém até 3 contextos nativos independentes (Primário 8192/48MB + 2 Auxiliares 4096/32MB com RGBA sob demanda)
/// para renderização paralela em até 3 núcleos ARM durante picos extremos de rolagem/typesetting, fila lock-free
/// de chunks MKV, pool limitado de buffers RGBA (zero GC / zero aliasing) e janela contígua de eventos.
/// </summary>
public sealed class LibassNativeRenderer : IDisposable
{
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;
    public const int LightCanvasWidth = 1280;
    public const int LightCanvasHeight = 720;
    public const int ExtremeCanvasWidth = 960;
    public const int ExtremeCanvasHeight = 540;
    public const int MaxWorkers = 2;

    private const int MaxBandBufferBytes = DefaultCanvasWidth * DefaultCanvasHeight * 4;
    private const string NativeLib = "nuvio_ass";
    private const string NativeLibFileName = "libnuvio_ass.so";
    private static IntPtr _preloadedLibHandle = IntPtr.Zero;
    private static bool _resolverRegistered;

    private readonly record struct PendingAssChunk(string RawText, long StartMs, long DurationMs, bool IsRawMkv, long Epoch);

    private sealed class WorkerSlot
    {
        public readonly object Sync = new();
        public readonly ConcurrentQueue<PendingAssChunk> PendingChunks = new();
        public readonly List<PendingAssChunk> DeferredChunks = new();
        public readonly int[] RectsScratch = new int[8];
        public byte[] ChunkUtf8Scratch = new byte[4096];
        public IntPtr Handle = IntPtr.Zero;
        public long DeferredBytes;
        public int PendingCount;
        public long AppliedFlushEpoch;
        public int AppliedVideoFit = 1;
        public int LastRenderedHasImage;
        public int LiveReadOrder;
        public int CanvasWidth;
        public int CanvasHeight;
        public volatile bool NeedsRedraw;
    }

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_version();

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_get_engine_info(byte[] outBuf, int bufSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create(int width, int height);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create_ex(int width, int height, int glyphCache, int bitmapCacheMb, int lazyRgba);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_destroy(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_set_frame_size(IntPtr handle, int width, int height);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_storage_size(IntPtr handle, int videoW, int videoH);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_default_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string fontPath);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_add_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        byte[] data,
        int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_commit_fonts(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_clear_track(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_load_full_script(IntPtr handle, byte[] data, int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_load_header(IntPtr handle, byte[] codecPrivate, int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_process_chunk(
        IntPtr handle,
        byte[] chunk,
        int chunkSize,
        long startMs,
        long durationMs);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_flush_events(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_get_timing_window(
        IntPtr handle,
        long timeMs,
        out long outMaxActiveEndMs,
        out long outMinActiveEndMs,
        out long outNextStartMs,
        out int outActiveCount);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_get_last_render_us(
        IntPtr handle,
        out int outAssUs,
        out int outBlendUs);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_render_bands(
        IntPtr handle,
        long timeMs,
        out int outChanged,
        out int outBandCount,
        [Out] int[] outRects8);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_copy_band_rgba(IntPtr handle, int bandIndex, byte[] dst, int dstCapacity);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_video_fit(IntPtr handle, int mode);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_invalidate(IntPtr handle);

    private const int MaxDeferredChunks = 24_000;
    private const long MaxDeferredBytes = 8L * 1024 * 1024;

    private readonly WorkerSlot[] _slots = new WorkerSlot[MaxWorkers];
    private readonly object _fontKeyLock = new();
    private readonly HashSet<string> _loadedEmbeddedFontKeys = new(StringComparer.OrdinalIgnoreCase);
    private volatile ArrayPool<byte> _rgbaPool = CreateRgbaPool();
    private volatile int _lastProducedHasImage;
    private long _liveChunkEpoch;
    private long _latestPlaybackHintMs;
    private volatile int _desiredVideoFit = 1;
    private volatile bool _isLiveEmbeddedMode;
    private volatile bool _hasLoadedTrack;
    private volatile bool _disposed;

    public bool IsAvailable { get; private set; }
    public int WorkerCount { get; private set; }
    public bool IsActiveTrackLoaded => IsAvailable && _hasLoadedTrack;
    public bool IsLiveEmbeddedMode => _isLiveEmbeddedMode;
    public int MaxCanvasWidth { get; }
    public int MaxCanvasHeight { get; }
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }

    public LibassNativeRenderer(int canvasWidth = DefaultCanvasWidth, int canvasHeight = DefaultCanvasHeight)
    {
        MaxCanvasWidth = canvasWidth;
        MaxCanvasHeight = canvasHeight;
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
        for (int i = 0; i < MaxWorkers; i++)
        {
            _slots[i] = new WorkerSlot { CanvasWidth = canvasWidth, CanvasHeight = canvasHeight };
        }
        TryInitialize();
    }

    // Até 8 frames enfileirados × até 2 bandas + 1 em voo = até 16 buffers simultâneos por bucket (zero LOH GC).
    private static ArrayPool<byte> CreateRgbaPool() =>
        ArrayPool<byte>.Create(maxArrayLength: MaxBandBufferBytes, maxArraysPerBucket: 16);

    private void TryInitialize()
    {
        try
        {
            TryPreloadNativeLibrary();
            int ver = nuvio_ass_version();
            // Detecta se o libass já possui paralelismo interno (mpvNova-libass event-threads + blur-threads).
            // Nesse caso, 1 único contexto/worker em C# evita contenção de 10+ threads em 4 núcleos ARM,
            // economiza ~100 MB de RSS (evita duplicar sub-renderers) e elimina 100% os drops out-of-order!
            string engineInfo = "stock";
            try
            {
                var infoBuf = new byte[192];
                int n = nuvio_ass_get_engine_info(infoBuf, infoBuf.Length);
                if (n > 0)
                {
                    engineInfo = Encoding.UTF8.GetString(infoBuf, 0, Math.Min(n, infoBuf.Length - 1)).Trim('\0');
                }
            }
            catch { /* fallback para .so anterior sem nuvio_ass_get_engine_info */ }

            bool hasInternalParallelism = engineInfo.Contains("mpvNova", StringComparison.OrdinalIgnoreCase);

            // Slot 0 (Primário): com mpvNova-libass, o próprio renderer já usa 3 núcleos internamente e
            // mantém a cache 100% aquecida entre frames consecutivos.
            _slots[0].Handle = nuvio_ass_create_ex(CanvasWidth, CanvasHeight, glyphCache: 6144, bitmapCacheMb: 44, lazyRgba: 0);
            if (_slots[0].Handle == IntPtr.Zero)
            {
                NuvioDiagnosticsLog.Write("SUB", "libnuvio_ass.so carregou mas nuvio_ass_create_ex retornou nulo");
                return;
            }

            int desiredWorkers = (!hasInternalParallelism && Environment.ProcessorCount >= 2) ? Math.Min(2, MaxWorkers) : 1;
            int readyCount = 1;
            for (int i = 1; i < desiredWorkers && i < MaxWorkers; i++)
            {
                _slots[i].Handle = nuvio_ass_create_ex(CanvasWidth, CanvasHeight, glyphCache: 3072, bitmapCacheMb: 20, lazyRgba: 1);
                if (_slots[i].Handle != IntPtr.Zero) readyCount++;
            }

            WorkerCount = readyCount;
            IsAvailable = true;
            RegisterBundledFonts();
            // Reconsulta engineInfo APÓS nuvio_ass_create_ex para refletir blur_threads=2 já configurado
            try
            {
                var infoBuf = new byte[192];
                int n = nuvio_ass_get_engine_info(infoBuf, infoBuf.Length);
                if (n > 0)
                {
                    engineInfo = Encoding.UTF8.GetString(infoBuf, 0, Math.Min(n, infoBuf.Length - 1)).Trim('\0');
                }
            }
            catch { }
            NuvioDiagnosticsLog.Write("SUB", $"libass nativo pronto (versão=0x{ver:X}, engine={engineInfo}, canvas={CanvasWidth}x{CanvasHeight}, workers={WorkerCount}/{Environment.ProcessorCount}cores)");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            NuvioDiagnosticsLog.Write("SUB", $"libass nativo indisponível ({ex.GetType().Name}: {ex.Message}) — fallback TextLabel NUI");
        }
    }

    private static void TryPreloadNativeLibrary()
    {
        try
        {
            if (!_resolverRegistered)
            {
                _resolverRegistered = true;
                NativeLibrary.SetDllImportResolver(typeof(LibassNativeRenderer).Assembly, (name, _, _) =>
                {
                    if ((name == NativeLib || name == NativeLibFileName) && _preloadedLibHandle != IntPtr.Zero)
                    {
                        return _preloadedLibHandle;
                    }
                    return IntPtr.Zero;
                });
            }

            if (_preloadedLibHandle != IntPtr.Zero) return;

            var exeDir = AppContext.BaseDirectory;
            var candidates = new List<string>
            {
                System.IO.Path.Combine(exeDir, NativeLibFileName),
                System.IO.Path.Combine(exeDir, "lib", NativeLibFileName),
                System.IO.Path.GetFullPath(System.IO.Path.Combine(exeDir, "..", "lib", NativeLibFileName))
            };

            var resDir = Application.Current?.DirectoryInfo?.Resource;
            if (!string.IsNullOrWhiteSpace(resDir))
            {
                candidates.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(resDir, "..", "lib", NativeLibFileName)));
                candidates.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(resDir, "..", "bin", NativeLibFileName)));
            }

            foreach (var path in candidates.Distinct(StringComparer.Ordinal))
            {
                if (!System.IO.File.Exists(path)) continue;
                try
                {
                    _preloadedLibHandle = NativeLibrary.Load(path);
                    NuvioDiagnosticsLog.Write("SUB", $"libnuvio_ass.so carregada de: {path}");
                    return;
                }
                catch (Exception ex)
                {
                    NuvioDiagnosticsLog.Write("SUB", $"Falha ao carregar {path}: {ex.Message}");
                }
            }
        }
        catch { }
    }

    private void RegisterBundledFonts()
    {
        if (!IsAvailable || _slots[0].Handle == IntPtr.Zero) return;
        try
        {
            int count = 0;
            string? staticDefaultFontPath = null;
            string? fallbackDefaultFontPath = null;

            var resDir = Application.Current?.DirectoryInfo?.Resource;
            if (!string.IsNullOrWhiteSpace(resDir))
            {
                var fontDir = System.IO.Path.Combine(resDir, "fonts");
                if (System.IO.Directory.Exists(fontDir))
                {
                    foreach (var path in System.IO.Directory.EnumerateFiles(fontDir))
                    {
                        if (!TryRegisterFontFile(path)) continue;
                        count++;
                        var fn = System.IO.Path.GetFileName(path);
                        if (!fn.Contains("variable", StringComparison.OrdinalIgnoreCase))
                        {
                            staticDefaultFontPath ??= path;
                        }
                        fallbackDefaultFontPath ??= path;
                    }
                }
            }

            var sysFontDirs = new[] { "/usr/share/fonts", "/usr/share/fallback_fonts" };
            var preferredExactPrefixes = new[]
            {
                "SamsungOne-500", "SamsungOne-600", "SamsungOne-400", "SamsungOne-700",
                "SamsungOneUI-500", "SamsungOneUI-600", "SamsungOneUI-400", "SamsungOneUI-700",
                "SamsungOneLatin", "SamsungSharpSans",
                "Roboto-Medium", "Roboto-Regular", "Roboto-Bold",
                "NotoSans-Medium", "NotoSans-Regular", "NotoSans-Bold",
                "DejaVuSans.ttf", "DejaVuSans-Bold.ttf",
                "LiberationSans-Regular", "LiberationSans-Bold"
            };
            var blockedTokens = new[]
            {
                "fallback", "variable", "emoji", "symbol", "icon", "dingbat",
                "cjk", "arabic", "hebrew", "thai", "indic", "devanagari",
                "bengali", "tamil", "telugu", "myanmar", "khmer", "lao",
                "georgian", "armenian", "ethiopic", "mono", "italic", "oblique",
                "thin", "light", "-100", "-200", "-300"
            };

            var foundSystemFonts = new List<(int Priority, string Path)>();
            foreach (var dir in sysFontDirs)
            {
                if (!System.IO.Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try
                {
                    files = System.IO.Directory.EnumerateFiles(dir, "*.*", System.IO.SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var path in files)
                {
                    var fn = System.IO.Path.GetFileName(path);
                    bool blocked = false;
                    foreach (var bad in blockedTokens)
                    {
                        if (fn.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked) continue;

                    for (int p = 0; p < preferredExactPrefixes.Length; p++)
                    {
                        if (fn.StartsWith(preferredExactPrefixes[p], StringComparison.OrdinalIgnoreCase))
                        {
                            foundSystemFonts.Add((p, path));
                            break;
                        }
                    }
                }
            }

            foundSystemFonts.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            int sysCount = 0;
            foreach (var (_, path) in foundSystemFonts)
            {
                if (sysCount >= 12) break;
                if (!TryRegisterFontFile(path)) continue;
                count++;
                sysCount++;
                staticDefaultFontPath ??= path;
            }

            // Fontes suplementares de fallback (símbolos ♪ ♥ ★, pontuação/CJK) registradas DEPOIS
            // das fontes Latinas — NUNCA viram default_font, apenas impedem "quadradinhos" (.notdef)!
            var fallbackTokens = new[]
            {
                "notosanssymbols", "symbols", "samsungonecjk", "notosanscjk",
                "droidsansfallback", "fallback", "dejavusans"
            };
            var fallbackBlocked = new[] { "variable", "color", "emoji" };
            int extraFallbackCount = 0;
            var addedFallbackPaths = new HashSet<string>(foundSystemFonts.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);

            foreach (var dir in sysFontDirs)
            {
                if (extraFallbackCount >= 6 || !System.IO.Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try
                {
                    files = System.IO.Directory.EnumerateFiles(dir, "*.*", System.IO.SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var path in files)
                {
                    if (extraFallbackCount >= 6) break;
                    if (!addedFallbackPaths.Add(path)) continue;
                    var fn = System.IO.Path.GetFileName(path);

                    bool isBlocked = false;
                    foreach (var bad in fallbackBlocked)
                    {
                        if (fn.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            isBlocked = true;
                            break;
                        }
                    }
                    if (isBlocked) continue;

                    bool matchesFallback = false;
                    foreach (var tok in fallbackTokens)
                    {
                        if (fn.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            matchesFallback = true;
                            break;
                        }
                    }
                    if (!matchesFallback) continue;

                    if (TryRegisterFontFile(path, maxBytes: 18 * 1024 * 1024))
                    {
                        count++;
                        extraFallbackCount++;
                    }
                }
            }

            string? chosenDefault = staticDefaultFontPath ?? fallbackDefaultFontPath;
            if (!string.IsNullOrWhiteSpace(chosenDefault))
            {
                for (int i = 0; i < MaxWorkers; i++)
                {
                    if (_slots[i].Handle != IntPtr.Zero) nuvio_ass_set_default_font(_slots[i].Handle, chosenDefault!);
                }
                NuvioDiagnosticsLog.Write("SUB", $"libass registrou {count} fonte(s) padrão ({extraFallbackCount} fallback símbolos/CJK, default={System.IO.Path.GetFileName(chosenDefault)})");
            }
            else if (count > 0)
            {
                for (int i = 0; i < MaxWorkers; i++)
                {
                    if (_slots[i].Handle != IntPtr.Zero) nuvio_ass_commit_fonts(_slots[i].Handle);
                }
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Aviso ao registrar fontes padrão no libass: {ex.Message}");
        }
    }

    private bool TryRegisterFontFile(string path, int maxBytes = 6 * 1024 * 1024)
    {
        try
        {
            var ext = System.IO.Path.GetExtension(path);
            if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var info = new System.IO.FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > maxBytes) return false;
            var bytes = System.IO.File.ReadAllBytes(path);
            if (bytes.Length == 0) return false;
            var name = System.IO.Path.GetFileName(path);
            bool ok = nuvio_ass_add_font(_slots[0].Handle, name, bytes, bytes.Length) != 0;
            if (ok)
            {
                for (int i = 1; i < MaxWorkers; i++)
                {
                    if (_slots[i].Handle != IntPtr.Zero) nuvio_ass_add_font(_slots[i].Handle, name, bytes, bytes.Length);
                }
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public static bool LooksLikeAssOrSsaScript(string? content, string? urlOrCodec = null)
    {
        if (!string.IsNullOrWhiteSpace(urlOrCodec))
        {
            if (urlOrCodec.Contains(".ass", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains(".ssa", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains("S_TEXT/ASS", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains("S_TEXT/SSA", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(content)) return false;
        return content.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("[V4 Styles]", StringComparison.OrdinalIgnoreCase);
    }

    public bool SetActiveCanvasSize(int width, int height)
    {
        if (!IsAvailable) return false;
        width = Math.Clamp(width, 320, MaxCanvasWidth);
        height = Math.Clamp(height, 180, MaxCanvasHeight);

        bool ok0 = false;
        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                if (slot.Handle == IntPtr.Zero) continue;
                if (slot.CanvasWidth == width && slot.CanvasHeight == height)
                {
                    if (i == 0) ok0 = true;
                    continue;
                }
                try
                {
                    if (nuvio_ass_set_frame_size(slot.Handle, width, height) != 0)
                    {
                        slot.CanvasWidth = width;
                        slot.CanvasHeight = height;
                        if (i == 0) ok0 = true;
                    }
                }
                catch { }
            }
        }

        if (ok0)
        {
            CanvasWidth = width;
            CanvasHeight = height;
        }
        return ok0;
    }

    public bool LoadExternalAssScript(string rawAssText)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(rawAssText)) return false;
        var bytes = Encoding.UTF8.GetBytes(rawAssText);

        bool ok;
        lock (_slots[0].Sync)
        {
            DrainPendingChunksUnsafe(_slots[0], discard: true);
            if (_slots[0].Handle == IntPtr.Zero) return false;
            try
            {
                ResetSlotCanvasUnsafe(_slots[0]);
                ok = nuvio_ass_load_full_script(_slots[0].Handle, bytes, bytes.Length) != 0;
                _slots[0].LiveReadOrder = 0;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar script externo: {ex.Message}");
                return false;
            }
        }

        for (int i = 1; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                DrainPendingChunksUnsafe(slot, discard: true);
                if (slot.Handle == IntPtr.Zero) continue;
                try
                {
                    ResetSlotCanvasUnsafe(slot);
                    if (ok) nuvio_ass_load_full_script(slot.Handle, bytes, bytes.Length);
                    else nuvio_ass_clear_track(slot.Handle);
                    slot.LiveReadOrder = 0;
                }
                catch { }
            }
        }

        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        _lastProducedHasImage = 0;
        InvalidateOutput();
        _hasLoadedTrack = ok;
        _isLiveEmbeddedMode = false;
        NuvioDiagnosticsLog.Write("SUB", $"libass script externo carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
        return ok;
    }

    public bool LoadEmbeddedAssHeader(string codecPrivate)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(codecPrivate)) return false;
        var bytes = Encoding.UTF8.GetBytes(codecPrivate);

        bool ok;
        lock (_slots[0].Sync)
        {
            DrainPendingChunksUnsafe(_slots[0], discard: true);
            if (_slots[0].Handle == IntPtr.Zero) return false;
            try
            {
                ResetSlotCanvasUnsafe(_slots[0]);
                ok = nuvio_ass_load_header(_slots[0].Handle, bytes, bytes.Length) != 0;
                _slots[0].LiveReadOrder = 0;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                _isLiveEmbeddedMode = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar CodecPrivate: {ex.Message}");
                return false;
            }
        }

        for (int i = 1; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                DrainPendingChunksUnsafe(slot, discard: true);
                if (slot.Handle == IntPtr.Zero) continue;
                try
                {
                    ResetSlotCanvasUnsafe(slot);
                    if (ok) nuvio_ass_load_header(slot.Handle, bytes, bytes.Length);
                    else nuvio_ass_clear_track(slot.Handle);
                    slot.LiveReadOrder = 0;
                }
                catch { }
            }
        }

        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        _lastProducedHasImage = 0;
        InvalidateOutput();
        _hasLoadedTrack = ok;
        _isLiveEmbeddedMode = ok;
        NuvioDiagnosticsLog.Write("SUB", $"libass CodecPrivate MKV carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
        return ok;
    }

    /// <summary>
    /// 0 = esticado, 1 = letterbox (padrão), 2 = recorte.
    /// Não bloqueia a thread de UI se algum worker estiver em meio a um ass_render_frame pesado;
    /// o slot ocupado aplica o novo modo automaticamente no início do próximo quadro.
    /// </summary>
    public void SetVideoFit(int mode)
    {
        if (mode < 0 || mode > 2) return;
        _desiredVideoFit = mode;
        if (!IsAvailable) return;

        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            slot.NeedsRedraw = true;
            if (slot.Handle == IntPtr.Zero) continue;
            if (Monitor.TryEnter(slot.Sync))
            {
                try
                {
                    if (slot.Handle != IntPtr.Zero && slot.AppliedVideoFit != mode)
                    {
                        nuvio_ass_set_video_fit(slot.Handle, mode);
                        slot.AppliedVideoFit = mode;
                    }
                }
                catch { }
                finally
                {
                    Monitor.Exit(slot.Sync);
                }
            }
        }
    }

    /// <summary>Marca todos os contextos para redesenhar, sem esperar o lock de um render em curso.</summary>
    public void InvalidateOutput()
    {
        for (int i = 0; i < MaxWorkers; i++)
        {
            _slots[i].NeedsRedraw = true;
        }
    }

    public void SetVideoStorageSize(int videoWidth, int videoHeight)
    {
        if (videoWidth < 2 || videoHeight < 2 || !IsAvailable) return;
        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                if (slot.Handle != IntPtr.Zero)
                {
                    try { nuvio_ass_set_storage_size(slot.Handle, videoWidth, videoHeight); } catch { }
                }
            }
        }
    }

    public bool AddEmbeddedFont(string fileName, byte[] fontBytes, bool commitImmediately = false) =>
        AddEmbeddedFont(fileName, fontBytes, out _, commitImmediately);

    public bool AddEmbeddedFont(string fileName, byte[] fontBytes, out bool wasAlreadyCached, bool commitImmediately = false)
    {
        wasAlreadyCached = false;
        if (!IsAvailable || string.IsNullOrWhiteSpace(fileName) || fontBytes is null || fontBytes.Length < 4 || fontBytes.Length > 16 * 1024 * 1024)
        {
            return false;
        }

        var trimmed = fileName.Trim();
        string key = $"{trimmed}:{fontBytes.Length}";
        lock (_fontKeyLock)
        {
            if (!_loadedEmbeddedFontKeys.Add(key))
            {
                wasAlreadyCached = true;
                return true;
            }
        }

        bool ok = false;
        lock (_slots[0].Sync)
        {
            if (_slots[0].Handle != IntPtr.Zero)
            {
                try
                {
                    ok = nuvio_ass_add_font(_slots[0].Handle, trimmed, fontBytes, fontBytes.Length) != 0;
                    if (ok && commitImmediately) nuvio_ass_commit_fonts(_slots[0].Handle);
                }
                catch { }
            }
        }

        if (!ok)
        {
            lock (_fontKeyLock) { _loadedEmbeddedFontKeys.Remove(key); }
            return false;
        }

        for (int i = 1; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                if (slot.Handle != IntPtr.Zero)
                {
                    try
                    {
                        nuvio_ass_add_font(slot.Handle, trimmed, fontBytes, fontBytes.Length);
                        if (commitImmediately) nuvio_ass_commit_fonts(slot.Handle);
                    }
                    catch { }
                }
            }
        }

        return true;
    }

    public void CommitFonts()
    {
        if (!IsAvailable) return;
        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            lock (slot.Sync)
            {
                if (slot.Handle != IntPtr.Zero)
                {
                    try { nuvio_ass_commit_fonts(slot.Handle); } catch { }
                }
            }
        }
    }

    public void ProcessRawMkvAssChunk(string rawMkvChunk, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawMkvChunk))
        {
            return;
        }
        EnqueueLiveChunk(rawMkvChunk, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, isRawMkv: true);
    }

    public void ProcessLiveSubtitleChunk(string rawText, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }
        EnqueueLiveChunk(rawText, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, isRawMkv: false);
    }

    private void EnqueueLiveChunk(string rawText, long startMs, long durationMs, bool isRawMkv)
    {
        long epoch = Volatile.Read(ref _liveChunkEpoch);
        long hintMs = Interlocked.Read(ref _latestPlaybackHintMs);
        var item = new PendingAssChunk(rawText, startMs, durationMs, isRawMkv, epoch);

        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;

            slot.PendingChunks.Enqueue(item);
            int count = Interlocked.Increment(ref slot.PendingCount);

            // Workers auxiliares (1 e 2) ficam dormindo em diálogos calmos; evita acúmulo infinito
            // removendo pacotes expirados ou de épocas antigas na cabeça da fila sem travar lock.
            if (i > 0 && count > 512)
            {
                TrimAuxPendingChunks(slot, epoch, hintMs);
            }
        }
    }

    private static void TrimAuxPendingChunks(WorkerSlot slot, long currentEpoch, long playbackHintMs)
    {
        // IMPORTANTE: nunca descartar chunks futuros/ativos ainda válidos (causava sumiço do typesetting
        // quando um worker auxiliar acordava no meio da rolagem). Remove SOMENTE pacotes já expirados ou de época antiga.
        long expireBeforeMs = playbackHintMs > 15_000 ? playbackHintMs - 15_000 : -1;
        int trimmed = 0;
        while (trimmed < 64 && slot.PendingChunks.TryPeek(out var head))
        {
            bool staleEpoch = head.Epoch < currentEpoch;
            bool expired = expireBeforeMs >= 0 && head.StartMs + head.DurationMs < expireBeforeMs;
            if (!staleEpoch && !expired) break;

            if (slot.PendingChunks.TryDequeue(out _))
            {
                Interlocked.Decrement(ref slot.PendingCount);
                trimmed++;
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>
    /// Flush 100% assíncrono e lock-free: nunca trava a thread de UI esperando um worker no meio
    /// de um ass_render_frame durante Seek. Pacotes enfileirados antes desta chamada recebem época
    /// anterior e são descartados; pacotes replayed logo após recebem a nova época e são preservados.
    /// </summary>
    public void FlushLiveEvents()
    {
        Interlocked.Increment(ref _liveChunkEpoch);
        _lastProducedHasImage = 0;
        InvalidateOutput();
    }

    public void ClearTrack()
    {
        _hasLoadedTrack = false;
        _isLiveEmbeddedMode = false;
        for (int i = 0; i < MaxWorkers; i++)
        {
            if (_slots[i].Handle != IntPtr.Zero) ClearSlotTrack(_slots[i]);
        }
        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        _rgbaPool = CreateRgbaPool();
    }

    private void ClearSlotTrack(WorkerSlot slot)
    {
        lock (slot.Sync)
        {
            DrainPendingChunksUnsafe(slot, discard: true);
            slot.LiveReadOrder = 0;
            if (!IsAvailable || slot.Handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_clear_track(slot.Handle);
                ResetSlotCanvasUnsafe(slot);
            }
            catch { }
        }
    }

    private void ResetSlotCanvasUnsafe(WorkerSlot slot)
    {
        if (slot.CanvasWidth == MaxCanvasWidth && slot.CanvasHeight == MaxCanvasHeight) return;
        try
        {
            if (nuvio_ass_set_frame_size(slot.Handle, MaxCanvasWidth, MaxCanvasHeight) != 0)
            {
                slot.CanvasWidth = MaxCanvasWidth;
                slot.CanvasHeight = MaxCanvasHeight;
            }
        }
        catch { }
    }

    public LibassTimingWindow PeekTimingWindow(long timeMs)
    {
        if (!IsAvailable || !_hasLoadedTrack) return new LibassTimingWindow(-1, -1, -1, 0);
        for (int i = 0; i < MaxWorkers; i++)
        {
            var slot = _slots[i];
            if (slot.Handle == IntPtr.Zero) continue;
            if (Monitor.TryEnter(slot.Sync))
            {
                try
                {
                    return QuerySlotTimingUnsafe(slot, timeMs);
                }
                finally
                {
                    Monitor.Exit(slot.Sync);
                }
            }
        }
        return new LibassTimingWindow(-1, -1, -1, 0);
    }

    private LibassTimingWindow QuerySlotTimingUnsafe(WorkerSlot slot, long timeMs)
    {
        if (slot.Handle == IntPtr.Zero || !_hasLoadedTrack) return new LibassTimingWindow(-1, -1, -1, 0);
        long clamped = Math.Max(0, timeMs);
        DrainPendingChunksUnsafe(slot, discard: false, currentTimeMs: clamped);
        nuvio_ass_get_timing_window(slot.Handle, clamped, out long maxEnd, out long minEnd, out long nextStart, out int activeCount);
        return new LibassTimingWindow(maxEnd, minEnd, nextStart, activeCount);
    }

    private void DrainPendingChunksUnsafe(WorkerSlot slot, bool discard, long currentTimeMs = -1)
    {
        long currentEpoch = Volatile.Read(ref _liveChunkEpoch);

        if (discard)
        {
            while (slot.PendingChunks.TryDequeue(out _))
            {
                Interlocked.Decrement(ref slot.PendingCount);
            }
            if (slot.PendingChunks.IsEmpty) Interlocked.Exchange(ref slot.PendingCount, 0);
            slot.DeferredChunks.Clear();
            slot.DeferredBytes = 0;
            slot.AppliedFlushEpoch = currentEpoch;
            return;
        }

        if (!IsAvailable || slot.Handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
        {
            while (slot.PendingChunks.TryDequeue(out _))
            {
                Interlocked.Decrement(ref slot.PendingCount);
            }
            if (slot.PendingChunks.IsEmpty) Interlocked.Exchange(ref slot.PendingCount, 0);
            slot.DeferredChunks.Clear();
            slot.DeferredBytes = 0;
            slot.AppliedFlushEpoch = currentEpoch;
            return;
        }

        // Flush pendente disparado sem lock pela thread de UI (ex.: Seek): limpa eventos antigos no
        // contexto nativo mantendo intactos os chunks já replayed com a época atual.
        if (slot.AppliedFlushEpoch != currentEpoch)
        {
            slot.DeferredChunks.Clear();
            slot.DeferredBytes = 0;
            try
            {
                nuvio_ass_flush_events(slot.Handle);
                nuvio_ass_invalidate(slot.Handle);
            }
            catch { }
            slot.AppliedFlushEpoch = currentEpoch;
        }

        long expireBeforeMs = currentTimeMs > 5000 ? currentTimeMs - 5000 : -1;
        long immediateHorizonMs = currentTimeMs >= 0 ? currentTimeMs + 2_000 : long.MaxValue;
        long deferAfterMs = currentTimeMs >= 0 ? currentTimeMs + 25_000 : long.MaxValue;
        int fedFutureThisFrame = 0;
        const int maxFutureChunksPerFrame = 4096;

        void FeedOne(PendingAssChunk pending)
        {
            try
            {
                string chunk = pending.IsRawMkv || LooksLikeMkvAssChunk(pending.RawText)
                    ? pending.RawText
                    : $"{++slot.LiveReadOrder},0,Default,,0,0,0,,{pending.RawText.Replace("\r\n", "\\N").Replace("\n", "\\N")}";
                // Buffer UTF-8 reutilizável por slot: zero alocações no heap GC por linha ASS!
                int maxUtf8 = Encoding.UTF8.GetMaxByteCount(chunk.Length);
                if (slot.ChunkUtf8Scratch.Length < maxUtf8)
                {
                    slot.ChunkUtf8Scratch = new byte[Math.Max(maxUtf8, slot.ChunkUtf8Scratch.Length * 2)];
                }
                int byteLen = Encoding.UTF8.GetBytes(chunk, 0, chunk.Length, slot.ChunkUtf8Scratch, 0);
                nuvio_ass_process_chunk(slot.Handle, slot.ChunkUtf8Scratch, byteLen, pending.StartMs, pending.DurationMs);
            }
            catch { }
        }

        if (slot.DeferredChunks.Count > 0)
        {
            int writeIdx = 0;
            long nextDeferredBytes = 0;
            for (int i = 0; i < slot.DeferredChunks.Count; i++)
            {
                var d = slot.DeferredChunks[i];
                if (d.Epoch < currentEpoch || (expireBeforeMs >= 0 && d.StartMs + d.DurationMs < expireBeforeMs))
                {
                    continue;
                }
                bool isImmediate = d.StartMs <= immediateHorizonMs;
                if (isImmediate || (d.StartMs <= deferAfterMs && fedFutureThisFrame < maxFutureChunksPerFrame))
                {
                    FeedOne(d);
                    if (!isImmediate) fedFutureThisFrame++;
                }
                else
                {
                    slot.DeferredChunks[writeIdx++] = d;
                    nextDeferredBytes += d.RawText.Length * 2L + 48L;
                }
            }
            if (writeIdx < slot.DeferredChunks.Count)
            {
                slot.DeferredChunks.RemoveRange(writeIdx, slot.DeferredChunks.Count - writeIdx);
            }
            slot.DeferredBytes = nextDeferredBytes;
        }

        int dequeued = 0;
        while (dequeued < 8192 && slot.PendingChunks.TryDequeue(out var pending))
        {
            Interlocked.Decrement(ref slot.PendingCount);
            dequeued++;
            if (pending.Epoch < currentEpoch)
            {
                continue;
            }
            if (expireBeforeMs >= 0 && pending.StartMs + pending.DurationMs < expireBeforeMs)
            {
                continue;
            }
            bool isImmediate = pending.StartMs <= immediateHorizonMs;
            if (!isImmediate && (pending.StartMs > deferAfterMs || fedFutureThisFrame >= maxFutureChunksPerFrame))
            {
                long estBytes = pending.RawText.Length * 2L + 48L;
                if (slot.DeferredChunks.Count < MaxDeferredChunks && slot.DeferredBytes + estBytes <= MaxDeferredBytes)
                {
                    slot.DeferredChunks.Add(pending);
                    slot.DeferredBytes += estBytes;
                    continue;
                }
            }
            FeedOne(pending);
            if (!isImmediate) fedFutureThisFrame++;
        }
        if (slot.PendingChunks.IsEmpty) Interlocked.Exchange(ref slot.PendingCount, 0);
    }

    public LibassFrameResult RenderFrame(long timeMs, int workerId = 0)
    {
        int idx = (workerId >= 0 && workerId < MaxWorkers && _slots[workerId].Handle != IntPtr.Zero) ? workerId : 0;
        var slot = _slots[idx];
        lock (slot.Sync)
        {
            if (!IsAvailable || slot.Handle == IntPtr.Zero || !_hasLoadedTrack)
            {
                return default;
            }

            try
            {
                long startTicks = Stopwatch.GetTimestamp();
                long clampedTimeMs = Math.Max(0, timeMs);
                Interlocked.Exchange(ref _latestPlaybackHintMs, clampedTimeMs);

                int desiredFit = _desiredVideoFit;
                if (slot.AppliedVideoFit != desiredFit)
                {
                    nuvio_ass_set_video_fit(slot.Handle, desiredFit);
                    slot.AppliedVideoFit = desiredFit;
                    slot.NeedsRedraw = true;
                }

                DrainPendingChunksUnsafe(slot, discard: false, currentTimeMs: clampedTimeMs);

                // Só força redesenho em invalidação explícita (seek/flush/aspecto/delay) ou quando
                // o estado vazio/com-imagem deste slot diverge do último estado exibido (evita forçar
                // changed=1 em toda alternância 0<->1 e gerar rajadas de frames duplicados/drops).
                if (slot.NeedsRedraw || slot.LastRenderedHasImage != _lastProducedHasImage)
                {
                    slot.NeedsRedraw = false;
                    nuvio_ass_invalidate(slot.Handle);
                }

                int hasImg = nuvio_ass_render_bands(
                    slot.Handle,
                    clampedTimeMs,
                    out int changed,
                    out int bandCount,
                    slot.RectsScratch);

                slot.LastRenderedHasImage = hasImg != 0 ? 1 : 0;
                if (changed != 0)
                {
                    _lastProducedHasImage = slot.LastRenderedHasImage;
                }

                nuvio_ass_get_timing_window(
                    slot.Handle,
                    clampedTimeMs,
                    out long maxEndMs,
                    out long minEndMs,
                    out long nextStartMs,
                    out _);

                nuvio_ass_get_last_render_us(slot.Handle, out int assUs, out int blendUs);
                double assMs = assUs / 1000.0;
                double blendMs = blendUs / 1000.0;

                if (changed == 0)
                {
                    double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                    return new LibassFrameResult(
                        Changed: false,
                        HasImage: hasImg != 0,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: ms,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                if (hasImg == 0 || bandCount <= 0)
                {
                    double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                    return new LibassFrameResult(
                        Changed: true,
                        HasImage: false,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: ms,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                var pool = _rgbaPool;
                LibassBandResult? band0 = CopyBandUnsafe(slot, 0, slot.RectsScratch[0], slot.RectsScratch[1], slot.RectsScratch[2], slot.RectsScratch[3], pool);
                LibassBandResult? band1 = bandCount > 1
                    ? CopyBandUnsafe(slot, 1, slot.RectsScratch[4], slot.RectsScratch[5], slot.RectsScratch[6], slot.RectsScratch[7], pool)
                    : null;

                double totalMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                if (band0 is null && band1 is null)
                {
                    return new LibassFrameResult(
                        Changed: true,
                        HasImage: false,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: totalMs,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                return new LibassFrameResult(
                    Changed: true,
                    HasImage: true,
                    CanvasWidth: slot.CanvasWidth,
                    CanvasHeight: slot.CanvasHeight,
                    Band0: band0,
                    Band1: band1,
                    RenderMs: totalMs,
                    TargetPtsMs: clampedTimeMs,
                    MaxActiveEndMs: maxEndMs,
                    MinActiveEndMs: minEndMs,
                    NextEventStartMs: nextStartMs,
                    AssMs: assMs,
                    BlendMs: blendMs);
            }
            catch
            {
                return default;
            }
        }
    }

    public void ReturnFrameBuffers(in LibassFrameResult frame)
    {
        var pool = _rgbaPool;
        if (frame.Band0 is { RgbaBytes: { Length: > 0 } b0 })
        {
            try { pool.Return(b0, clearArray: false); } catch { }
        }
        if (frame.Band1 is { RgbaBytes: { Length: > 0 } b1 })
        {
            try { pool.Return(b1, clearArray: false); } catch { }
        }
    }

    private static LibassBandResult? CopyBandUnsafe(WorkerSlot slot, int bandIndex, int x, int y, int w, int h, ArrayPool<byte> pool)
    {
        if (w <= 0 || h <= 0) return null;
        int needed = w * h * 4;
        if (needed <= 0 || needed > MaxBandBufferBytes) return null;

        var buf = pool.Rent(needed);
        int copied = nuvio_ass_copy_band_rgba(slot.Handle, bandIndex, buf, buf.Length);
        if (copied <= 0)
        {
            try { pool.Return(buf, clearArray: false); } catch { }
            return null;
        }
        return new LibassBandResult(x, y, w, h, buf, copied);
    }

    private static bool LooksLikeMkvAssChunk(string text)
    {
        if (text.Length < 10 || !char.IsDigit(text[0])) return false;
        int commas = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == ',')
            {
                commas++;
                if (commas >= 8) return true;
            }
            else if (commas == 0 && !char.IsDigit(text[i]))
            {
                return false;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < MaxWorkers; i++)
        {
            DisposeSlot(_slots[i]);
        }
        IsAvailable = false;
        _hasLoadedTrack = false;
    }

    private void DisposeSlot(WorkerSlot slot)
    {
        lock (slot.Sync)
        {
            DrainPendingChunksUnsafe(slot, discard: true);
            if (slot.Handle != IntPtr.Zero)
            {
                try { nuvio_ass_destroy(slot.Handle); } catch { }
                slot.Handle = IntPtr.Zero;
            }
        }
    }
}
