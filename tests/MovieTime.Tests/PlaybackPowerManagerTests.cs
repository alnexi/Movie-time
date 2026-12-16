using System;
using MovieTime.App.Services;
using Xunit;

namespace MovieTime.Tests;

public sealed class PlaybackPowerManagerTests
{
    private sealed class FakePowerRequest : IPlaybackPowerRequest
    {
        public int AcquireCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public bool IsHeld => AcquireCount > ReleaseCount;

        public IDisposable? Acquire()
        {
            AcquireCount++;
            return new Lease(this);
        }

        private sealed class Lease(FakePowerRequest owner) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                owner.ReleaseCount++;
            }
        }
    }

    [Fact]
    public void OnePlayerPlaying_AcquiresSleepAndDisplayRequest()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();

        manager.SetPlaying(player, true);

        Assert.True(request.IsHeld);
        Assert.Equal(1, request.AcquireCount);
    }

    [Fact]
    public void PlaybackPaused_ReleasesRequest()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();
        manager.SetPlaying(player, true);

        manager.SetPlaying(player, false);

        Assert.False(request.IsHeld);
        Assert.Equal(1, request.ReleaseCount);
    }

    [Fact]
    public void PlaybackStopped_ReleasesRequest()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();
        manager.SetPlaying(player, true);

        manager.SetPlaying(player, false);

        Assert.False(request.IsHeld);
    }

    [Fact]
    public void PlaybackCompleted_ReleasesRequest()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();
        manager.SetPlaying(player, true);

        manager.SetPlaying(player, false);

        Assert.False(request.IsHeld);
    }

    [Fact]
    public void PlaybackWindowClosed_ReleasesRequestWhenNoOtherPlayerPlays()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();
        manager.SetPlaying(player, true);

        manager.SetPlaying(player, false);

        Assert.False(request.IsHeld);
        Assert.Equal(1, request.ReleaseCount);
    }

    [Fact]
    public void TwoPlayersPlaying_RemainHeldWhenOnlyOneCloses()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var first = new object();
        var second = new object();
        manager.SetPlaying(first, true);
        manager.SetPlaying(second, true);

        manager.SetPlaying(first, false);

        Assert.True(request.IsHeld);
        Assert.Equal(1, request.AcquireCount);
        Assert.Equal(0, request.ReleaseCount);
    }

    [Fact]
    public void OneWindowPausedWhileAnotherPlays_RemainsHeld()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var paused = new object();
        var playing = new object();
        manager.SetPlaying(paused, true);
        manager.SetPlaying(playing, true);

        manager.SetPlaying(paused, false);

        Assert.True(request.IsHeld);
    }

    [Fact]
    public void ApplicationShutdown_ReleasesAllOutstandingRequests()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        manager.SetPlaying(new object(), true);
        manager.SetPlaying(new object(), true);

        manager.Dispose();

        Assert.False(request.IsHeld);
        Assert.Equal(1, request.ReleaseCount);
        manager.SetPlaying(new object(), true);
        Assert.False(request.IsHeld);
    }

    [Fact]
    public void RepeatedStates_DoNotDuplicateOrLeakAcquisitions()
    {
        var request = new FakePowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();

        manager.SetPlaying(player, true);
        manager.SetPlaying(player, true);
        manager.SetPlaying(player, false);
        manager.SetPlaying(player, false);

        Assert.Equal(1, request.AcquireCount);
        Assert.Equal(1, request.ReleaseCount);
        Assert.False(request.IsHeld);
    }

    [Fact]
    public void FailedAcquisition_IsRetriedOnNextStateChange()
    {
        var request = new FlakyPowerRequest();
        var manager = new PlaybackPowerManager(request);
        var player = new object();

        manager.SetPlaying(player, true);
        Assert.False(request.IsHeld);

        request.Allow = true;
        manager.SetPlaying(player, true);
        Assert.True(request.IsHeld);
    }

    private sealed class FlakyPowerRequest : IPlaybackPowerRequest
    {
        public bool Allow { get; set; }
        public bool IsHeld;
        private readonly object _lease = new();

        public IDisposable? Acquire()
        {
            if (!Allow) return null;
            IsHeld = true;
            return new ValueLease(() => IsHeld = false);
        }
    }

    private sealed class ValueLease(Action release) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            release();
        }
    }
}
