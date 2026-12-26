namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Relógio anti-jitter com mediana + deriva suave (smooth-over-exact) para legendas ASS no Samsung Tizen.
/// Portado e adaptado em C# a partir de `src/relogio.c` (branch `claude/subtitle-frame-lock`) do projeto
/// Nuvio Native Legacy / Namer03 (`Namer03/NuvioLN-prebuilds`, GPL-3.0).
///
/// Resolve dois problemas medidos em TVs Samsung (Tizen `MediaPlayer.GetPlayPosition()`):
/// 1) Leituras lentas ocasionais (IPC > 40ms, cauda até 600ms+): descartadas quando a incerteza
///    (`queryMs / 2`) excede 20ms e houve leitura rápida nos últimos 1,5s;
/// 2) Saltos de passo da mediana: o offset aplicado deriva suavemente até a mediana a no máximo
///    4 ms/s (só dá snap no início, após seek ou se divergir > 60ms), preservando o ritmo 3:2.
/// </summary>
public sealed class SubtitleSmoothClock
{
    public const int WindowCapacity = 24;
    public const double MaxGoodHalfQueryMs = 20.0;
    public const double RecentGoodWindowMs = 1500.0;
    public const double SmoothSlewMsPerSec = 4.0;
    public const double SmoothSnapJumpMs = 60.0;
    public const int SmoothMinSamples = 8;
    public const double SeekJumpThresholdMs = 750.0;
    public const double BackwardToleranceMs = 250.0;
    public const double StallPositionFreezeMs = 250.0;
    public const double PredictionCapMs = 1000.0;
    public const double ExtrapolationGraceMs = 87.5; // 0.35s * 0.25

    private readonly double[] _offsets = new double[WindowCapacity];
    private readonly double[] _sortScratch = new double[WindowCapacity];
    private int _count;
    private int _nextIndex;
    private double _rate = 1.0;
    private bool _hasSample;
    private bool _wasPlaying;
    private double _lastPosMs;
    private double _lastNowMs;
    private double _lastGoodNowMs = -1e9;
    private double _outputMs;
    private bool _smoothInitialized;
    private double _smoothOffsetMs;
    private double _smoothLastNowMs;

    public bool IsInitialized => _hasSample;
    public double LastOutputMs => _outputMs;
    public int SampleCount => _count;

    public void Reset(long positionMs, long nowTicksMs)
    {
        double pos = Math.Max(0.0, positionMs);
        _count = 0;
        _nextIndex = 0;
        _hasSample = true;
        _wasPlaying = false;
        _lastPosMs = pos;
        _lastNowMs = nowTicksMs;
        _lastGoodNowMs = -1e9;
        _outputMs = pos;
        _smoothInitialized = false;
        _smoothOffsetMs = 0.0;
        _smoothLastNowMs = nowTicksMs;
    }

    public void SetRate(double playbackRate)
    {
        double clamped = playbackRate > 0.05 && double.IsFinite(playbackRate) ? playbackRate : 1.0;
        if (Math.Abs(clamped - _rate) < 1e-6) return;
        _rate = clamped;
        _count = 0;
        _nextIndex = 0;
        _smoothInitialized = false;
    }

    /// <summary>
    /// Registra uma amostra de `GetPlayPosition()` carimbada no ponto médio da consulta.
    /// Retorna `true` se houve um salto grande (>= 750ms ou recuo > 250ms), indicando que o
    /// chamador deve limpar a fila de frames pré-renderizados.
    /// </summary>
    public bool AddSample(long reportedPosMs, double sampleMidNowMs, double halfQueryUncertaintyMs, bool isPlaying)
    {
        double pos = Math.Max(0.0, reportedPosMs);
        double rate = _rate > 0.0 ? _rate : 1.0;

        // Filtra leituras lentas de IPC da TV (incerteza > 20ms) enquanto leituras rápidas continuam chegando
        if (isPlaying && _wasPlaying && _count >= 4 &&
            halfQueryUncertaintyMs > MaxGoodHalfQueryMs &&
            sampleMidNowMs >= _lastGoodNowMs &&
            (sampleMidNowMs - _lastGoodNowMs) < RecentGoodWindowMs)
        {
            return false;
        }

        if (halfQueryUncertaintyMs <= MaxGoodHalfQueryMs)
        {
            _lastGoodNowMs = sampleMidNowMs;
        }

        if (!isPlaying)
        {
            _wasPlaying = false;
            _count = 0;
            _nextIndex = 0;
            _smoothInitialized = false;
            _lastPosMs = pos;
            _lastNowMs = sampleMidNowMs;
            _hasSample = true;
            _outputMs = pos;
            return false;
        }

        if (!_wasPlaying)
        {
            _wasPlaying = true;
            _count = 0;
            _nextIndex = 0;
            _smoothInitialized = false;
        }

        if (_hasSample && _count > 0 && Math.Abs(pos - _lastPosMs) < 0.5)
        {
            // Mesma posição repetida: só considera parada/buffering se passou mais de 250ms reais
            if (sampleMidNowMs - _lastNowMs > StallPositionFreezeMs)
            {
                _count = 0;
                _nextIndex = 0;
                _smoothInitialized = false;
                _outputMs = pos;
                _lastNowMs = sampleMidNowMs;
            }
            return false;
        }

        bool majorJump = false;
        double off = pos - sampleMidNowMs * rate;
        if (_count > 0)
        {
            double curMedian = ComputeMedianOffset();
            bool bigOffsetJump = Math.Abs(off - curMedian) > SeekJumpThresholdMs;
            bool bigBackward = _hasSample && pos < _lastPosMs - BackwardToleranceMs;
            if (bigOffsetJump || bigBackward)
            {
                _count = 0;
                _nextIndex = 0;
                _smoothInitialized = false;
                _outputMs = pos;
                majorJump = true;
            }
        }

        _offsets[_nextIndex] = off;
        _nextIndex = (_nextIndex + 1) % WindowCapacity;
        if (_count < WindowCapacity) _count++;

        _lastPosMs = pos;
        _lastNowMs = sampleMidNowMs;
        _hasSample = true;
        return majorJump;
    }

    public double ReadMs(double nowMs, bool isPlaying)
    {
        if (!_hasSample) return 0.0;
        if (!isPlaying || _count == 0)
        {
            _outputMs = _lastPosMs;
            return _lastPosMs;
        }

        double rate = _rate > 0.0 ? _rate : 1.0;
        double smoothOff = ComputeSmoothOffset(nowMs);
        double v = nowMs * rate + smoothOff;

        // Teto de extrapolação além da última amostra (evita avanço solto em buffering)
        double elapsed = Math.Max(0.0, nowMs - _lastNowMs);
        double cappedElapsed = elapsed < PredictionCapMs ? elapsed : PredictionCapMs;
        double ceiling = _lastPosMs + (cappedElapsed + ExtrapolationGraceMs) * rate;
        if (v > ceiling) v = ceiling;

        if (v < _lastPosMs - BackwardToleranceMs)
        {
            v = _lastPosMs;
        }

        // Monotônico entre saltos reais (evita tremedeira quando uma amostra adiantada sai da janela)
        if (v < _outputMs && (_outputMs - v) < BackwardToleranceMs)
        {
            v = _outputMs;
        }

        _outputMs = v;
        return v;
    }

    private double ComputeMedianOffset()
    {
        int n = _count;
        for (int i = 0; i < n; i++)
        {
            double x = _offsets[i];
            int j = i;
            while (j > 0 && _sortScratch[j - 1] > x)
            {
                _sortScratch[j] = _sortScratch[j - 1];
                j--;
            }
            _sortScratch[j] = x;
        }
        return (n & 1) != 0
            ? _sortScratch[n / 2]
            : (_sortScratch[(n / 2) - 1] + _sortScratch[n / 2]) * 0.5;
    }

    private double ComputeSmoothOffset(double nowMs)
    {
        double target = ComputeMedianOffset();
        if (!_smoothInitialized ||
            _count < SmoothMinSamples ||
            nowMs < _smoothLastNowMs ||
            Math.Abs(target - _smoothOffsetMs) > SmoothSnapJumpMs)
        {
            _smoothOffsetMs = target;
        }
        else
        {
            double maxStep = (nowMs - _smoothLastNowMs) * (SmoothSlewMsPerSec / 1000.0);
            if (target > _smoothOffsetMs + maxStep) _smoothOffsetMs += maxStep;
            else if (target < _smoothOffsetMs - maxStep) _smoothOffsetMs -= maxStep;
            else _smoothOffsetMs = target;
        }

        _smoothInitialized = true;
        _smoothLastNowMs = nowMs;
        return _smoothOffsetMs;
    }
}
