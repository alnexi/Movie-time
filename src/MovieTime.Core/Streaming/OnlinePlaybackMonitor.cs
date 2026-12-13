namespace MovieTime.Core.Streaming;

public sealed record OnlinePlaybackMeasurements(TimeSpan? TimeToPlaying, int RebufferCount, bool IsBuffering);

/// <summary>Per-player event reducer. Playing is a LibVLC engine event, not a rendered-frame measurement.</summary>
public sealed class OnlinePlaybackMonitor(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _started;
    private TimeSpan? _timeToPlaying;
    private bool _buffering;
    private int _rebufferCount;

    public void Reset()
    {
        lock (_gate)
        {
            _started = _clock.GetTimestamp();
            _timeToPlaying = null;
            _buffering = false;
            _rebufferCount = 0;
        }
    }

    public void Playing()
    {
        lock (_gate)
        {
            _timeToPlaying ??= _clock.GetElapsedTime(_started);
            _buffering = false;
        }
    }

    public void Buffering(bool buffering)
    {
        lock (_gate)
        {
            if (buffering && !_buffering && _timeToPlaying.HasValue) _rebufferCount++;
            _buffering = buffering;
        }
    }

    public OnlinePlaybackMeasurements Snapshot()
    {
        lock (_gate) return new(_timeToPlaying, _rebufferCount, _buffering);
    }
}
