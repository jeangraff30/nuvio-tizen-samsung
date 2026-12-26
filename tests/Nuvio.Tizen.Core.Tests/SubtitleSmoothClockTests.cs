using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class SubtitleSmoothClockTests
{
    [Fact]
    public void AddSample_IgnoresSlowQueries_WhileRecentFastReadsArrive()
    {
        var clock = new SubtitleSmoothClock();
        clock.Reset(10_000, nowTicksMs: 1_000);

        // Alimenta 6 leituras rápidas (incerteza 4ms) -> offset real = +9000ms
        for (int i = 0; i < 6; i++)
        {
            long now = 1_000 + i * 100;
            clock.AddSample(reportedPosMs: 10_000 + i * 100, sampleMidNowMs: now, halfQueryUncertaintyMs: 4.0, isPlaying: true);
        }

        double beforeSlow = clock.ReadMs(1_600, isPlaying: true);
        Assert.InRange(beforeSlow, 10_595.0, 10_605.0);

        // Leitura lenta de 600ms (incerteza 300ms > 20ms) com posição distorcida em +250ms deve ser ignorada!
        bool jumped = clock.AddSample(reportedPosMs: 10_950, sampleMidNowMs: 1_700, halfQueryUncertaintyMs: 300.0, isPlaying: true);
        Assert.False(jumped);
        Assert.Equal(6, clock.SampleCount);

        double afterSlow = clock.ReadMs(1_700, isPlaying: true);
        Assert.InRange(afterSlow, 10_695.0, 10_705.0);
    }

    [Fact]
    public void ReadMs_DriftsSmoothlyAtMost4MsPerSec_InsteadOfSteppingOnSmallMedianShift()
    {
        var clock = new SubtitleSmoothClock();
        clock.Reset(50_000, nowTicksMs: 1_000);

        // 12 amostras estáveis com offset = +49_000ms (ultrapassa SmoothMinSamples = 8)
        for (int i = 0; i < 12; i++)
        {
            long t = 1_000 + i * 100;
            clock.AddSample(50_000 + i * 100, t, halfQueryUncertaintyMs: 3.0, isPlaying: true);
        }
        double baseline = clock.ReadMs(2_200, isPlaying: true);
        Assert.InRange(baseline, 51_195.0, 51_205.0);

        // Empurra a mediana em +30ms (abaixo do snap de 60ms)
        for (int i = 0; i < 16; i++)
        {
            long t = 2_300 + i * 50;
            clock.AddSample(51_330 + i * 50, t, halfQueryUncertaintyMs: 3.0, isPlaying: true);
        }

        // Após 1 segundo (t = 3_200), a deriva máxima permitida é ~4ms (não um salto seco de +30ms!)
        double afterOneSec = clock.ReadMs(3_200, isPlaying: true);
        double offsetFromLinear = afterOneSec - 52_200.0;
        Assert.InRange(offsetFromLinear, 1.0, 5.5);
    }

    [Fact]
    public void AddSample_DetectsMajorSeekJump_AndSnapsImmediately()
    {
        var clock = new SubtitleSmoothClock();
        clock.Reset(20_000, nowTicksMs: 1_000);

        for (int i = 0; i < 10; i++)
        {
            long t = 1_000 + i * 100;
            clock.AddSample(20_000 + i * 100, t, halfQueryUncertaintyMs: 3.0, isPlaying: true);
        }
        _ = clock.ReadMs(2_000, isPlaying: true);

        // Seek +30s (muito acima de 750ms)
        bool jumped = clock.AddSample(51_000, sampleMidNowMs: 2_050, halfQueryUncertaintyMs: 5.0, isPlaying: true);
        Assert.True(jumped);
        Assert.Equal(1, clock.SampleCount);

        double snapped = clock.ReadMs(2_050, isPlaying: true);
        Assert.InRange(snapped, 50_995.0, 51_005.0);
    }

    [Fact]
    public void ReadMs_RemainsMonotonicAcrossSmallJitter_AndFreezesWhenPaused()
    {
        var clock = new SubtitleSmoothClock();
        clock.Reset(30_000, nowTicksMs: 1_000);

        clock.AddSample(30_000, 1_000, 2.0, isPlaying: true);
        clock.AddSample(30_100, 1_100, 2.0, isPlaying: true);
        double t1 = clock.ReadMs(1_200, isPlaying: true);

        // Pequeno recuo de 40ms na amostra seguinte não faz o relógio andar para trás
        clock.AddSample(30_160, 1_200, 2.0, isPlaying: true);
        double t2 = clock.ReadMs(1_210, isPlaying: true);
        Assert.True(t2 >= t1);

        // Em pausa, fixa exatamente na última posição reportada
        clock.AddSample(30_250, 1_300, 2.0, isPlaying: false);
        Assert.Equal(30_250.0, clock.ReadMs(5_000, isPlaying: false));
    }
}
