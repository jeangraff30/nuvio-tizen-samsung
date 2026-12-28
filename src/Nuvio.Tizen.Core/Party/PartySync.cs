namespace Nuvio.Tizen.Core.Party;

public abstract record PartyCorrection
{
    public sealed record InSync : PartyCorrection;
    public sealed record Seek(long PositionMs) : PartyCorrection;
    public sealed record Nudge(float Rate) : PartyCorrection;
}

public abstract record OwnSeekResult
{
    public sealed record Behind(long PositionMs) : OwnSeekResult;
    public sealed record CatchUp : OwnSeekResult;
    public sealed record Blocked : OwnSeekResult;
}

/// <summary>
/// Drift correction, playback projection, coordinator selection, and Host-Only seek evaluation
/// with exact parity to NuvioTV Android PartySync.kt.
/// </summary>
public static class PartySync
{
    public const long NudgeStartMs = 250L;
    public const long NudgeStopMs = 80L;
    public const long SeekThresholdMs = 1_500L;
    public const long PausedToleranceMs = 500L;
    public const float NudgeFactor = 0.05f;
    public const long SeekNoticeMs = 2_000L;
    public const long RejoinGapMs = 2_000L;
    public const long BehindStepMs = 5_000L;

    public static long ExpectedPositionMs(PartyPlayback playback, long nowMs, long durationMs = 0L)
    {
        long position;
        if (playback.Paused)
        {
            position = playback.PositionMs;
        }
        else
        {
            long elapsed = Math.Max(0L, nowMs - playback.At);
            position = playback.PositionMs + (long)(elapsed * playback.Rate);
        }
        long clamped = Math.Max(0L, position);
        return durationMs > 0L ? Math.Min(clamped, durationMs) : clamped;
    }

    public static bool IsNewer(PartyPlayback candidate, PartyPlayback? current)
    {
        if (current is null) return true;
        if (candidate.Seq != current.Seq) return candidate.Seq > current.Seq;
        return string.CompareOrdinal(candidate.MemberId ?? string.Empty, current.MemberId ?? string.Empty) > 0;
    }

    public static PartyCorrection GetCorrection(
        long localPositionMs,
        long expectedPositionMs,
        PartyPlayback playback,
        bool nudging,
        bool allowNudge = true,
        long seekThresholdMs = SeekThresholdMs,
        long pausedToleranceMs = PausedToleranceMs)
    {
        long drift = localPositionMs - expectedPositionMs;
        long distance = Math.Abs(drift);
        if (playback.Paused)
        {
            return distance > pausedToleranceMs
                ? new PartyCorrection.Seek(expectedPositionMs)
                : new PartyCorrection.InSync();
        }

        if (distance > seekThresholdMs)
        {
            return new PartyCorrection.Seek(expectedPositionMs);
        }
        if (!allowNudge)
        {
            return new PartyCorrection.InSync();
        }
        long threshold = nudging ? NudgeStopMs : NudgeStartMs;
        if (distance > threshold)
        {
            float factor = drift > 0L ? 1f - NudgeFactor : 1f + NudgeFactor;
            return new PartyCorrection.Nudge(playback.Rate * factor);
        }
        return new PartyCorrection.InSync();
    }

    public static string? CoordinatorId(ActiveParty party)
    {
        var online = new HashSet<string>(party.Presence.Keys, StringComparer.Ordinal) { party.MemberId };
        if (!string.IsNullOrEmpty(party.HostMemberId) && online.Contains(party.HostMemberId))
        {
            return party.HostMemberId;
        }
        if (party.HostOnly)
        {
            return party.HostMemberId;
        }
        for (int i = 0; i < party.Members.Count; i++)
        {
            if (online.Contains(party.Members[i].Id)) return party.Members[i].Id;
        }
        return party.MemberId;
    }

    public static PartyAction? ActionOf(PartyPlayback? previous, PartyPlayback next)
    {
        if (previous is null || previous.Waiting || next.Waiting) return null;
        if (!string.Equals(previous.MediaKey, next.MediaKey, StringComparison.Ordinal)) return null;
        if (previous.Paused != next.Paused) return next.Paused ? PartyAction.Paused : PartyAction.Resumed;
        if (Math.Abs(previous.Rate - next.Rate) > 0.01f) return PartyAction.Speed;
        if (Math.Abs(next.PositionMs - ExpectedPositionMs(previous, next.At)) > SeekNoticeMs) return PartyAction.Seeked;
        return null;
    }

    public static OwnSeekResult EvaluateOwnSeek(long targetMs, long partyPositionMs, bool behind)
    {
        if (targetMs < partyPositionMs - RejoinGapMs) return new OwnSeekResult.Behind(targetMs);
        if (behind) return new OwnSeekResult.CatchUp();
        return new OwnSeekResult.Blocked();
    }

    public static bool ShouldRejoin(long gapMs, bool playing) => playing && gapMs <= RejoinGapMs;

    public static long ReportedGapMs(long gapMs)
    {
        long nonNeg = Math.Max(0L, gapMs);
        long rounded = (nonNeg + BehindStepMs / 2L) / BehindStepMs * BehindStepMs;
        return Math.Max(BehindStepMs, rounded);
    }

    public static List<string> WaitingMemberIds(ActiveParty party, IReadOnlySet<string> ignored)
    {
        var result = new List<string>();
        foreach (var kv in party.Presence)
        {
            var p = kv.Value;
            if (!string.Equals(p.MediaKey, party.Media.Key, StringComparison.Ordinal)) continue;
            if (p.Status is not (PartyMemberStatus.Loading or PartyMemberStatus.Buffering)) continue;
            if (ignored.Contains(p.MemberId)) continue;
            result.Add(p.MemberId);
        }
        return result;
    }
}
