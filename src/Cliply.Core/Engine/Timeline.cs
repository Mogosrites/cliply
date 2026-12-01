using System.Diagnostics;

namespace Cliply.Core.Engine;

/// <summary>
/// Shared recording clock (microseconds since session start, excluding paused time).
/// Video and audio timestamps are both derived from it, so they stay in sync.
/// Based on QueryPerformanceCounter (Stopwatch) – the same clock WASAPI and WGC report.
/// </summary>
public sealed class Timeline
{
    private readonly long _startTicks;
    private long _pausedTicks;
    private long _pauseStartTicks = -1;
    private readonly object _lock = new();

    public Timeline() => _startTicks = Stopwatch.GetTimestamp();

    public bool IsPaused { get { lock (_lock) return _pauseStartTicks >= 0; } }

    public long NowUs => QpcToUs(Stopwatch.GetTimestamp());

    /// <summary>Converts an absolute QPC value to timeline microseconds.</summary>
    public long QpcToUs(long qpc)
    {
        long paused;
        lock (_lock)
        {
            paused = _pausedTicks;
            if (_pauseStartTicks >= 0 && qpc > _pauseStartTicks) qpc = _pauseStartTicks;
        }
        long ticks = qpc - _startTicks - paused;
        return (long)(ticks * (1_000_000.0 / Stopwatch.Frequency));
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_pauseStartTicks < 0) _pauseStartTicks = Stopwatch.GetTimestamp();
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (_pauseStartTicks >= 0)
            {
                _pausedTicks += Stopwatch.GetTimestamp() - _pauseStartTicks;
                _pauseStartTicks = -1;
            }
        }
    }
}
