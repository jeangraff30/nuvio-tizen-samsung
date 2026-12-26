using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LibassLookaheadPolicyTests
{
    [Fact]
    public void IsContiguousBlockEnded_StaysVisibleDuringContinuousScrollAndClearsAtTrueGap()
    {
        Assert.False(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1327500,
            hasImage: true,
            contiguousEndMs: 1331000));

        Assert.False(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1331010,
            hasImage: true,
            contiguousEndMs: 1331000));

        Assert.True(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1331024,
            hasImage: true,
            contiguousEndMs: 1331000));
    }

    [Fact]
    public void IsOutOfOrderFrame_RejectsLateFrameOlderThanDisplayedPts()
    {
        Assert.False(LibassLookaheadPolicy.IsOutOfOrderFrame(frameTargetPtsMs: 1327350, lastDisplayedTargetPtsMs: -1));
        Assert.False(LibassLookaheadPolicy.IsOutOfOrderFrame(frameTargetPtsMs: 1327400, lastDisplayedTargetPtsMs: 1327350));
        Assert.True(LibassLookaheadPolicy.IsOutOfOrderFrame(frameTargetPtsMs: 1327350, lastDisplayedTargetPtsMs: 1327350));
        Assert.True(LibassLookaheadPolicy.IsOutOfOrderFrame(frameTargetPtsMs: 1327200, lastDisplayedTargetPtsMs: 1327350));
    }

    [Fact]
    public void ComputeCatchUpTargetPts_DoesNotSkipDuringContinuousScroll()
    {
        long target = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
            effectivePtsMs: 1327500,
            emaRenderMs: 110.0,
            contiguousEndMs: 1331000);

        Assert.InRange(target, 1327605, 1327630);
    }

    [Fact]
    public void ComputeCatchUpTargetPts_JumpsPastImminentTrueBlockEnd()
    {
        long target = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
            effectivePtsMs: 1330900,
            emaRenderMs: 240.0,
            contiguousEndMs: 1331000);

        Assert.Equal(1331010, target);
    }

    [Fact]
    public void ComputeAnimationStepMs_ScalesAcrossOneTwoAndThreeWorkers()
    {
        long one = LibassLookaheadPolicy.ComputeAnimationStepMs(emaRenderMs: 180.0, workerCount: 1);
        long two = LibassLookaheadPolicy.ComputeAnimationStepMs(emaRenderMs: 180.0, workerCount: 2);
        long three = LibassLookaheadPolicy.ComputeAnimationStepMs(emaRenderMs: 180.0, workerCount: 3);

        Assert.Equal(145, one);
        Assert.InRange(two, 100, 112);
        Assert.InRange(three, 78, 88);
    }

    [Fact]
    public void SnapToSceneBoundary_LandsRightAfterUpcomingSceneStart()
    {
        long snapped = LibassLookaheadPolicy.SnapToSceneBoundary(
            candidatePtsMs: 1327090,
            prevScheduledPtsMs: 1326950,
            contiguousEndMs: -1,
            nextStartMs: 1327000);

        Assert.Equal(1327010, snapped);
    }

    [Fact]
    public void ComputePresentThresholdPts_AppliesCompositorLeadOnlyWhilePlaying()
    {
        Assert.Equal(10170, LibassLookaheadPolicy.ComputePresentThresholdPts(10000, isPlaying: true));
        Assert.Equal(10018, LibassLookaheadPolicy.ComputePresentThresholdPts(10000, isPlaying: false));
    }

    [Fact]
    public void IsHeavyAndExtremeAssChunk_DistinguishesVectorDrawingsFromBezierClipsAndDialogue()
    {
        // Desenho vetorial (\p1) — máscara de tela de celular -> extremo (540p proativo)
        string phoneMask = "120,0,PhoneMask,,0,0,0,,{\\an7\\pos(100,200)\\p1}m 0 0 l 500 0 500 800 0 800";
        Assert.True(LibassLookaheadPolicy.IsExtremeAssChunk(phoneMask));
        Assert.True(LibassLookaheadPolicy.IsHeavyAssChunk(phoneMask));

        // Máscara bezier (\clip(m ...)) — karaokê OP2/ED2 Blue Box -> pesado (720p proativo), NÃO extremo
        string karaokeClip = "16101,8,OP2,,0,0,0,fx,{\\pos(429.1,104.5)\\clip(m 425.89 89.38 l 425.89 74.53)}Baka";
        Assert.False(LibassLookaheadPolicy.IsExtremeAssChunk(karaokeClip));
        Assert.True(LibassLookaheadPolicy.IsHeavyAssChunk(karaokeClip));

        // Diálogo simples e fade leve NÃO disparam troca proativa
        string dialogue = "548,0,Default,,0,0,0,,{\\pos(960,980)\\fad(200,200)}Olá, tudo bem?";
        Assert.False(LibassLookaheadPolicy.IsExtremeAssChunk(dialogue));
        Assert.False(LibassLookaheadPolicy.IsHeavyAssChunk(dialogue));
        Assert.False(LibassLookaheadPolicy.IsHeavyAssChunk("3,0,Top,miko,0000,0000,0000,,Isso é imperdoável!"));
    }

    [Fact]
    public void SelectProactiveTargetWidth_Picks540pForExtremeAnd720pForHeavyBeforeFirstFrame()
    {
        // Cena vetorial extrema vai direto 1080p -> 540p antes do 1º frame (sem passo 720p -> 540p no meio do scroll)
        Assert.Equal(960, LibassLookaheadPolicy.SelectProactiveTargetWidth(1920, 1280, 960, activeCount: 1, inHeavyChunkWindow: true, inExtremeChunkWindow: true));
        // Karaokê bezier / alta densidade vai para 720p
        Assert.Equal(1280, LibassLookaheadPolicy.SelectProactiveTargetWidth(1920, 1280, 960, activeCount: 1, inHeavyChunkWindow: true, inExtremeChunkWindow: false));
        Assert.Equal(1280, LibassLookaheadPolicy.SelectProactiveTargetWidth(1920, 1280, 960, activeCount: 10, inHeavyChunkWindow: false, inExtremeChunkWindow: false));
        // Diálogo normal mantém 1080p
        Assert.Equal(1920, LibassLookaheadPolicy.SelectProactiveTargetWidth(1920, 1280, 960, activeCount: 3, inHeavyChunkWindow: false, inExtremeChunkWindow: false));
        // Já em 540p não muda
        Assert.Equal(960, LibassLookaheadPolicy.SelectProactiveTargetWidth(960, 1280, 960, activeCount: 12, inHeavyChunkWindow: true, inExtremeChunkWindow: true));
    }
}
