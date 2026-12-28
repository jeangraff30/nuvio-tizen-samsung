using System.Diagnostics;

namespace Nuvio.Tizen.Core.Party;

/// <summary>
/// Monotonic clock anchored to Supabase Watch Party server time using minimum-RTT samples.
/// </summary>
public sealed class PartyClock
{
    private readonly object _lock = new();
    private long? _anchorServerMs;
    private long _anchorTicks;
    private long _bestRoundTripMs = long.MaxValue;

    public bool IsSynced
    {
        get { lock (_lock) { return _anchorServerMs.HasValue; } }
    }

    public long Mark() => Stopwatch.GetTimestamp();

    public long NowMs()
    {
        lock (_lock)
        {
            if (!_anchorServerMs.HasValue)
            {
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            var elapsedMs = (long)((Stopwatch.GetTimestamp() - _anchorTicks) * 1000.0 / Stopwatch.Frequency);
            return _anchorServerMs.Value + Math.Max(0L, elapsedMs);
        }
    }

    public void AddSample(long serverMs, long sentMarkTicks)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var roundTripMs = Math.Max(0L, (long)((nowTicks - sentMarkTicks) * 1000.0 / Stopwatch.Frequency));
        lock (_lock)
        {
            if (roundTripMs > _bestRoundTripMs) return;
            _bestRoundTripMs = roundTripMs;
            _anchorServerMs = serverMs + roundTripMs / 2L;
            _anchorTicks = nowTicks;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _anchorServerMs = null;
            _anchorTicks = 0;
            _bestRoundTripMs = long.MaxValue;
        }
    }
}
