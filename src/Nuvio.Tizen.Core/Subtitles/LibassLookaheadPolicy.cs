namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Política pura de sincronismo PTS, lookahead multi-worker e descarte seguro para o pipeline libass.
/// Regras:
/// 1) Pré-render antecipado de cortes de cena enquanto a CPU está ociosa;
/// 2) Cadência adaptativa para 1–3 workers paralelos durante rolagem/animação pesada;
/// 3) Garante monotonicidade estrita (nunca apresenta um frame mais antigo sobre um já exibido);
/// 4) NUNCA apaga/descarta legenda durante cadeia contínua de eventos frame-a-frame (42ms):
///    só oculta/expira quando o relógio realmente ultrapassa o fim contíguo (lacuna vazia real).
/// </summary>
public static class LibassLookaheadPolicy
{
    public const int MaxQueuedFrames = 8;
    public const long MaxQueuedBytes = 16L * 1024 * 1024;
    public const long ScenePreRenderWindowMs = 1400;
    public const long PresentEarlyToleranceMs = 18;
    /// <summary>
    /// Compensação fixa de latência do compositor Wayland/DALi + polling de posição (~1 frame extra em 24fps).
    /// Ajuste fino simples entre 135ms e 180ms conforme a TV.
    /// </summary>
    public const long CompositorPresentLeadMs = 170;
    public const long EmptyGapGraceMs = 24;

    /// <summary>
    /// Limite de PTS para apresentar um frame pré-renderizado da fila de lookahead.
    /// Durante reprodução contínua, compensa ~2-3 VSyncs (45ms) de latência do compositor DALi/Wayland
    /// (Marshal.Copy + PixelBuffer.Convert + upload GPU + triple-buffer) para casar com o plano de vídeo HW.
    /// </summary>
    public static long ComputePresentThresholdPts(long livePtsMs, bool isPlaying) =>
        isPlaying ? livePtsMs + CompositorPresentLeadMs : livePtsMs + PresentEarlyToleranceMs;

    /// <summary>
    /// Impede salto visual para trás quando um worker lento termina um frame mais antigo
    /// depois que outro worker já exibiu um frame com PTS mais avançado.
    /// </summary>
    public static bool IsOutOfOrderFrame(long frameTargetPtsMs, long lastDisplayedTargetPtsMs) =>
        lastDisplayedTargetPtsMs >= 0 && frameTargetPtsMs <= lastDisplayedTargetPtsMs;

    /// <summary>
    /// Retorna true SOMENTE quando o bloco contíguo de eventos terminou de verdade (lacuna vazia),
    /// evitando apagar ou piscar typesetting frame-a-frame de 42ms (ex.: rolagem de celular).
    /// </summary>
    public static bool IsContiguousBlockEnded(
        long livePtsMs,
        bool hasImage,
        long contiguousEndMs)
    {
        if (!hasImage) return false;
        return contiguousEndMs > 0 && livePtsMs >= contiguousEndMs + EmptyGapGraceMs;
    }

    /// <summary>
    /// Calcula o espaçamento ideal (ms) entre frames consecutivos no lookahead para 1–3 workers paralelos,
    /// equilibrando fluidez (até 25 FPS) e orçamento real de CPU sem acumular atraso.
    /// </summary>
    public static long ComputeAnimationStepMs(double emaRenderMs, int workerCount)
    {
        double parallelDivisor = workerCount >= 3 ? 2.20 : (workerCount >= 2 ? 1.70 : 1.0);
        double sustainable = emaRenderMs / parallelDivisor;
        long step = (long)Math.Ceiling(sustainable);
        return Math.Clamp(step, 42L, 145L);
    }

    /// <summary>
    /// Calcula até quantos milissegundos à frente do relógio de apresentação vale pré-renderizar durante
    /// animação ativa (mantém horizonte curto em cenas leves para zerar fila acumulada pós-pico).
    /// </summary>
    public static long ComputeLookaheadHorizonMs(double emaRenderMs)
    {
        if (emaRenderMs <= 35.0) return 360L;
        return Math.Clamp((long)Math.Round(emaRenderMs * 3.0), 360L, 900L);
    }

    /// <summary>
    /// Escolhe o timestamp inicial de recuperação quando não há frame pronto na fila cobrindo effectivePtsMs.
    /// Só salta além do fim se o bloco contíguo inteiro estiver acabando (lacuna real), nunca em degraus
    /// de 42ms de typesetting frame-a-frame.
    /// </summary>
    public static long ComputeCatchUpTargetPts(
        long effectivePtsMs,
        double emaRenderMs,
        long contiguousEndMs)
    {
        long leadMs = emaRenderMs > 25.0
            ? Math.Clamp((long)Math.Round(emaRenderMs * 1.05), 32L, 320L)
            : 16L;

        long target = effectivePtsMs + leadMs;

        if (contiguousEndMs > effectivePtsMs && target >= contiguousEndMs)
        {
            return contiguousEndMs + 10;
        }

        return target;
    }

    /// <summary>
    /// Ajusta um timestamp futuro de lookahead para pousar exatamente após fronteiras de cena/bloco
    /// em vez de atravessá-las no meio.
    /// </summary>
    public static long SnapToSceneBoundary(
        long candidatePtsMs,
        long prevScheduledPtsMs,
        long contiguousEndMs,
        long nextStartMs)
    {
        long snapped = candidatePtsMs;

        if (nextStartMs > prevScheduledPtsMs && nextStartMs < snapped)
        {
            snapped = nextStartMs + 10;
        }
        if (contiguousEndMs > prevScheduledPtsMs && contiguousEndMs < snapped)
        {
            long afterEnd = contiguousEndMs + 10;
            if (afterEnd < snapped)
            {
                snapped = afterEnd;
            }
        }

        return snapped;
    }

    public const int HeavyActiveEventDensityThreshold = 8;

    /// <summary>
    /// Detecta linhas ASS de typesetting vetorial extremo (desenhos vetoriais \p1..\p9 como máscaras
    /// de tela de celular, projeção 3D/perspectiva com blur/movimento ou linhas vetoriais >= 700 chars).
    /// Permite entrar proativamente em 540p ANTES do 1º frame da cena, sem jamais chamar ass_set_frame_size
    /// (que limpa todas as caches) no meio de um scroll/movimento!
    /// </summary>
    public static bool IsExtremeAssChunk(string? rawChunk)
    {
        if (string.IsNullOrEmpty(rawChunk)) return false;
        if (rawChunk.Length >= 700) return true;

        int braceIdx = rawChunk.IndexOf('{');
        if (braceIdx < 0) return false;

        int scan = braceIdx;
        while (scan >= 0 && scan < rawChunk.Length - 2)
        {
            int pIdx = rawChunk.IndexOf("\\p", scan, StringComparison.OrdinalIgnoreCase);
            if (pIdx < 0 || pIdx + 2 >= rawChunk.Length) break;
            char c = rawChunk[pIdx + 2];
            if (c >= '1' && c <= '9')
            {
                // Confirma desenho vetorial (\p1..\p9), não \pos / \pbo
                return true;
            }
            scan = pIdx + 2;
        }

        if (rawChunk.Length >= 180)
        {
            bool has3dTransform =
                rawChunk.IndexOf("\\frx", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawChunk.IndexOf("\\fry", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawChunk.IndexOf("\\fax", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawChunk.IndexOf("\\fay", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawChunk.IndexOf("\\org(", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0;

            if (has3dTransform &&
                (rawChunk.IndexOf("\\blur", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rawChunk.IndexOf("\\be", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rawChunk.IndexOf("\\move(", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rawChunk.IndexOf("\\t(", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detecta linhas ASS com alta carga de rasterização no libass (inclui casos extremos +
    /// máscaras bezier \clip(m ...)/\iclip(m ...) de karaokês de abertura/encerramento).
    /// </summary>
    public static bool IsHeavyAssChunk(string? rawChunk)
    {
        if (IsExtremeAssChunk(rawChunk)) return true;
        if (string.IsNullOrEmpty(rawChunk)) return false;

        int braceIdx = rawChunk.IndexOf('{');
        if (braceIdx < 0) return false;

        return rawChunk.IndexOf("\\clip(m", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0 ||
               rawChunk.IndexOf("\\iclip(m", braceIdx, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Retorna true quando há muitos eventos ASS ativos simultaneamente (ex.: typesetting de tela,
    /// comentários estilo Niconico ou karaokê por sílaba), justificando entrada proativa em 720p.
    /// </summary>
    public static bool IsHeavyEventDensity(int activeCount) =>
        activeCount >= HeavyActiveEventDensityThreshold;

    /// <summary>
    /// Seleciona a largura de canvas alvo ANTES de renderizar o 1º frame de uma cena pesada:
    /// - Cena vetorial/3D extrema (\p1..\p9, perspectiva 3D, >=700 chars) -> 540p (960) proativo;
    /// - Cena pesada (\clip bezier ou >=8 eventos simultâneos) -> 720p (1280) proativo;
    /// - Nunca reduz resolução novamente se já estiver igual ou abaixo do alvo (evita wipe de cache mid-scene).
    /// </summary>
    public static int SelectProactiveTargetWidth(
        int currentCanvasWidth,
        int lightCanvasWidth,
        int extremeCanvasWidth,
        int activeCount,
        bool inHeavyChunkWindow,
        bool inExtremeChunkWindow)
    {
        if (inExtremeChunkWindow && currentCanvasWidth > extremeCanvasWidth)
        {
            return extremeCanvasWidth;
        }
        if ((inHeavyChunkWindow || IsHeavyEventDensity(activeCount)) && currentCanvasWidth > lightCanvasWidth)
        {
            return lightCanvasWidth;
        }
        return currentCanvasWidth;
    }
}
