using System;
using System.Threading;

namespace MovieTime.Core.Playback;

/// <summary>
/// Single-instance timer abstraction governing playback HUD inactivity auto-hide.
/// </summary>
public interface IHudInactivityTimer : IDisposable
{
    /// <summary>
    /// Gets or sets the inactivity timeout duration before <see cref="Elapsed"/> is raised.
    /// </summary>
    TimeSpan Interval { get; set; }

    /// <summary>
    /// Raised when the inactivity interval elapses without a reset.
    /// </summary>
    event EventHandler? Elapsed;

    /// <summary>
    /// Starts the timer if stopped, or restarts its countdown back to <see cref="Interval"/>.
    /// </summary>
    void StartOrReset();

    /// <summary>
    /// Cancels any pending countdown without disposing the underlying timer.
    /// </summary>
    void Stop();
}

/// <summary>
/// Thread-safe, single-timer implementation backed by <see cref="Timer"/> so repeated
/// user activity resets the existing timer without creating duplicate timer instances.
/// </summary>
public sealed class SingleShotHudInactivityTimer : IHudInactivityTimer
{
    private readonly Timer _timer;
    private readonly object _lock = new();
    private bool _disposed;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(1000);

    public event EventHandler? Elapsed;

    public SingleShotHudInactivityTimer()
    {
        _timer = new Timer(OnTimerCallback, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void StartOrReset()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var interval = Interval > TimeSpan.Zero ? Interval : TimeSpan.FromMilliseconds(1);
            _timer.Change(interval, Timeout.InfiniteTimeSpan);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimerCallback(object? state)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Elapsed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Dispose();
        }
    }
}
