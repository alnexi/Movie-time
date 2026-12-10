using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.ViewModels;
using MovieTime.Core.Database;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Playback;
using MovieTime.Core.Services;
using Xunit;

namespace MovieTime.Tests;

public sealed class PlaybackInitializationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly PlaybackProgressRepository _progressRepository;

    public PlaybackInitializationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PlaybackInitTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_playback_init.db");

        var storage = new StoragePathService(_tempDir);
        _databaseService = new DatabaseService(storage, NullLogger<DatabaseService>.Instance, _dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _movieRepository = new MovieRepository(_databaseService);
        _mediaFileRepository = new MediaFileRepository(_databaseService);
        _progressRepository = new PlaybackProgressRepository(_databaseService);
    }

    public void Dispose()
    {
        _databaseService.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
        }
    }

    private sealed class FakeDisposableEngine : IDisposable
    {
        public string[]? SwapChainOptions { get; }
        public int DisposeCount => _disposeCount;
        private int _disposeCount;

        public FakeDisposableEngine(string[]? swapChainOptions)
        {
            SwapChainOptions = swapChainOptions;
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class FakeWarmupHandle : IDisposable
    {
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        private int _disposed;

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }
    }

    private sealed class CapturingSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ => d(state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class AsyncControllablePlayerService : IVlcPlayerService
    {
        public bool IsInitialized => true;
        public PlayerState State { get; private set; } = PlayerState.Idle;
        public bool IsPlaying => State == PlayerState.Playing;
        public long PositionMs => 0;
        public long DurationMs => 0;
        public float PositionRatio => 0;
        public int Volume => 100;
        public bool IsMuted => false;
        public float PlaybackRate => 1.0f;
        public IReadOnlyList<PlayerTrackInfo> AudioTracks => Array.Empty<PlayerTrackInfo>();
        public IReadOnlyList<PlayerTrackInfo> SubtitleTracks => Array.Empty<PlayerTrackInfo>();
        public int CurrentAudioTrackId => -1;
        public int CurrentSubtitleTrackId => -1;
        public string? ExternalAudioPath => null;
        public string? ExternalSubtitlePath => null;
        public long AudioDelayMs => 0;
        public SubtitleSettings CurrentSubtitleSettings => new();

        public int OpenCallCount;
        public int StopAsyncCallCount;
        public readonly TaskCompletionSource<bool> OpenStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string, int, Task<bool>>? OnOpenAsync;

#pragma warning disable CS0067
        public event Action<PlayerState>? StateChanged;
        public event Action<long, float>? PositionChanged;
        public event Action<long>? DurationChanged;
        public event Action? TracksChanged;
        public event Action<string>? PlaybackError;
        public event Action? MediaEnded;
        public event Action<long>? AudioDelayChanged;
        public event Action? SubtitleSettingsChanged;
        public event Action<float>? PlaybackRateChanged;
        public event Action<int, bool>? VolumeChanged;
#pragma warning restore CS0067

        public async Task<bool> OpenMediaAsync(string filePath, long startPositionMs = 0)
        {
            var index = Interlocked.Increment(ref OpenCallCount);
            OpenStarted.TrySetResult(true);
            if (OnOpenAsync != null)
            {
                return await OnOpenAsync(filePath, index).ConfigureAwait(false);
            }
            return true;
        }

        public void Play() { }
        public void Pause() { }
        public void TogglePlayPause() { }
        public void Stop() { }

        public Task StopAsync()
        {
            Interlocked.Increment(ref StopAsyncCallCount);
            State = PlayerState.Stopped;
            return Task.CompletedTask;
        }

        public void Seek(long positionMs) { }
        public void SeekRelative(long deltaMs) { }
        public void SetVolume(int volume) { }
        public void ToggleMute() { }
        public void SetPlaybackRate(float rate) { }
        public bool SetAudioTrack(int trackId) => false;
        public bool SetSubtitleTrack(int trackId) => false;
        public Task<bool> AddExternalAudioAsync(string audioFilePath) => Task.FromResult(false);
        public Task<bool> RemoveExternalAudioAsync() => Task.FromResult(false);
        public void SetAudioDelay(long delayMs) { }
        public void AdjustAudioDelay(long deltaMs) { }
        public Task<bool> AddExternalSubtitleAsync(string subtitleFilePath) => Task.FromResult(false);
        public Task<bool> RemoveExternalSubtitleAsync() => Task.FromResult(false);
        public Task ApplySubtitleSettingsAsync(SubtitleSettings settings) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task NotifySwapChainReady_DoesNotRunNativeFactorySynchronouslyOnUiContext()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        var syncCtx = new CapturingSyncContext();
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(syncCtx);

        int factoryThreadId = -1;
        SynchronizationContext? factorySyncCtx = null;
        int callerThreadId = Environment.CurrentManagedThreadId;

        try
        {
            coordinator.AttachSurface();
            coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0x111", "--winrt-swapchain=0x222"]);

            var result = await coordinator.EnsureEngineInitializedAsync(opts =>
            {
                factoryThreadId = Environment.CurrentManagedThreadId;
                factorySyncCtx = SynchronizationContext.Current;
                return new FakeDisposableEngine(opts);
            });

            Assert.True(result.HasSwapChain);
            Assert.NotNull(result.Engine);
            Assert.Null(factorySyncCtx);
            Assert.NotEqual(callerThreadId, factoryThreadId);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    [Fact]
    public async Task PrewarmAndFirstEngineInit_KeepsWarmupAliveDuringEngineCreationThenDisposesIt()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        int warmupCount = 0;
        var warmupHandle = new FakeWarmupHandle();

        await Task.WhenAll(
            coordinator.PrewarmAsync(() =>
            {
                Interlocked.Increment(ref warmupCount);
                return warmupHandle;
            }),
            coordinator.PrewarmAsync(() =>
            {
                Interlocked.Increment(ref warmupCount);
                return new FakeWarmupHandle();
            }));

        Assert.Equal(1, warmupCount);
        Assert.True(coordinator.IsPrewarmed);
        Assert.False(warmupHandle.IsDisposed);

        bool warmupStillAliveWhenFactoryRan = false;
        coordinator.AttachSurface();
        coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0xAAA", "--winrt-swapchain=0xBBB"]);

        var initResult = await coordinator.EnsureEngineInitializedAsync(opts =>
        {
            warmupStillAliveWhenFactoryRan = !warmupHandle.IsDisposed;
            return new FakeDisposableEngine(opts);
        });

        Assert.True(initResult.UsedWarmup);
        Assert.True(warmupStillAliveWhenFactoryRan);
        Assert.True(warmupHandle.IsDisposed);
        Assert.True(coordinator.IsInitialized);
    }

    [Fact]
    public async Task PrewarmInFlightWhenOpenArrives_SerializesWithoutDuplicateInitialization()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        var prewarmEntered = new ManualResetEventSlim(false);
        var allowPrewarmFinish = new ManualResetEventSlim(false);
        var warmupHandle = new FakeWarmupHandle();
        int engineCreateCount = 0;
        bool engineEnteredWhilePrewarmRunning = false;

        var prewarmTask = coordinator.PrewarmAsync(() =>
        {
            prewarmEntered.Set();
            allowPrewarmFinish.Wait(5000);
            return warmupHandle;
        });

        Assert.True(prewarmEntered.Wait(3000));

        coordinator.AttachSurface();
        coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0x1", "--winrt-swapchain=0x2"]);

        var openTask = coordinator.EnsureEngineInitializedAsync(opts =>
        {
            engineEnteredWhilePrewarmRunning = !prewarmTask.IsCompleted;
            Interlocked.Increment(ref engineCreateCount);
            return new FakeDisposableEngine(opts);
        });

        await Task.Delay(40);
        Assert.Equal(0, Volatile.Read(ref engineCreateCount));

        allowPrewarmFinish.Set();
        await prewarmTask;
        var res = await openTask;

        Assert.Equal(1, engineCreateCount);
        Assert.False(engineEnteredWhilePrewarmRunning);
        Assert.True(res.UsedWarmup);
        Assert.True(warmupHandle.IsDisposed);
    }

    [Fact]
    public async Task ConcurrentOpenRequests_SupersedeOlderOpenAndSerializeNativePlayback()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        coordinator.AttachSurface();

        int activeOpens = 0;
        int maxConcurrentOpens = 0;
        int firstExecuted = 0;
        int secondExecuted = 0;

        var firstWaitingStarted = new ManualResetEventSlim(false);

        var open1 = coordinator.ExecuteOpenAsync(async ct =>
        {
            firstWaitingStarted.Set();
            await coordinator.WaitForSwapChainReadyAsync(TimeSpan.FromSeconds(5), ct);
            Interlocked.Increment(ref firstExecuted);
            return true;
        });

        Assert.True(firstWaitingStarted.Wait(3000));

        var open2 = coordinator.ExecuteOpenAsync(async ct =>
        {
            var cur = Interlocked.Increment(ref activeOpens);
            lock (coordinator)
            {
                if (cur > maxConcurrentOpens) maxConcurrentOpens = cur;
            }
            try
            {
                await coordinator.WaitForSwapChainReadyAsync(TimeSpan.FromSeconds(5), ct);
                Interlocked.Increment(ref secondExecuted);
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref activeOpens);
            }
        });

        // Give open2 a moment to cancel open1, then complete swapchain
        await Task.Delay(30);
        coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0x10", "--winrt-swapchain=0x20"]);

        var res1 = await open1;
        var res2 = await open2;

        Assert.True(res1.WasCanceled);
        Assert.False(res1.Succeeded);
        Assert.Equal(0, firstExecuted);

        Assert.False(res2.WasCanceled);
        Assert.True(res2.Succeeded);
        Assert.Equal(1, secondExecuted);
        Assert.Equal(1, maxConcurrentOpens);
    }

    [Fact]
    public async Task SlowSwapChainTimeout_UpgradesEngineSafelyWhenSwapChainLaterArrives()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        coordinator.AttachSurface();

        var timedOutOptions = await coordinator.WaitForSwapChainReadyAsync(TimeSpan.FromMilliseconds(20));
        Assert.Null(timedOutOptions);

        var firstInit = await coordinator.EnsureEngineInitializedAsync(opts => new FakeDisposableEngine(opts));
        Assert.False(firstInit.HasSwapChain);
        Assert.False(firstInit.ReusedExisting);

        // Reuse existing when still no swapchain
        var secondInit = await coordinator.EnsureEngineInitializedAsync(opts => new FakeDisposableEngine(opts));
        Assert.True(secondInit.ReusedExisting);
        Assert.Same(firstInit.Engine, secondInit.Engine);

        // Now SwapChain arrives late -> upgrades engine cleanly & disposes fallback engine
        coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0x55", "--winrt-swapchain=0x66"]);
        var upgradedInit = await coordinator.EnsureEngineInitializedAsync(opts => new FakeDisposableEngine(opts));

        Assert.False(upgradedInit.ReusedExisting);
        Assert.True(upgradedInit.HasSwapChain);
        Assert.NotSame(firstInit.Engine, upgradedInit.Engine);
        Assert.Equal(1, firstInit.Engine.DisposeCount);
        Assert.Equal(new[] { "--winrt-d3dcontext=0x55", "--winrt-swapchain=0x66" }, upgradedInit.Engine.SwapChainOptions);
    }

    [Fact]
    public async Task AttachedSurface_AwaitsSwapChainOptionsBeforeCreatingTheEngine()
    {
        // Regression guard for the Beta 1 multi-window rendering bug: a playback window attaches
        // its VideoView surface before opening media, and the open flow must then wait for that
        // window's own Direct3D11 swap chain. Creating the engine without those options makes
        // LibVLC open a standalone video output window instead of rendering inside the window.
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        coordinator.AttachSurface();

        var waitTask = coordinator.WaitForSwapChainReadyAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted, "The open flow must wait while an attached surface has not reported its swap chain yet.");
        Assert.False(coordinator.HasSwapChainOptions);

        coordinator.NotifySwapChainReady(["--winrt-d3dcontext=0x77", "--winrt-swapchain=0x88"]);
        var options = await waitTask;
        Assert.Equal(new[] { "--winrt-d3dcontext=0x77", "--winrt-swapchain=0x88" }, options);

        var initResult = await coordinator.EnsureEngineInitializedAsync(opts => new FakeDisposableEngine(opts));
        Assert.True(initResult.HasSwapChain);
        Assert.Equal(options, initResult.Engine.SwapChainOptions);
    }

    [Fact]
    public async Task StopAsync_CancelsWaitingOpenWithoutDeadlock()
    {
        using var coordinator = new VlcPlaybackCoordinator<FakeDisposableEngine>();
        coordinator.AttachSurface();

        var openTask = coordinator.ExecuteOpenAsync(async ct =>
        {
            await coordinator.WaitForSwapChainReadyAsync(TimeSpan.FromSeconds(10), ct);
            return true;
        });

        await Task.Delay(25);
        int stopExecuted = 0;
        await coordinator.StopAsync(_ =>
        {
            Interlocked.Increment(ref stopExecuted);
            return Task.CompletedTask;
        });

        var openResult = await openTask;
        Assert.True(openResult.WasCanceled);
        Assert.Equal(1, stopExecuted);
    }

    [Fact]
    public async Task PlayerViewModel_StopPlaybackDuringOpen_DoesNotShowErrorDialog()
    {
        var mediaPath = Path.Combine(_tempDir, "sample_movie.mp4");
        File.WriteAllText(mediaPath, "dummy");

        var playerService = new AsyncControllablePlayerService();
        var openGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        playerService.OnOpenAsync = (_, _) => openGate.Task;

        using var vm = new PlayerViewModel(
            playerService,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance);

        var initTask = vm.InitializeAsync(mediaPath);
        await playerService.OpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await vm.StopPlaybackAsync();
        openGate.TrySetResult(false);
        await initTask;

        Assert.Equal(1, playerService.StopAsyncCallCount);
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task PlayerViewModel_SupersededOpen_DoesNotTriggerSpuriousErrorWhenOlderRequestFails()
    {
        var file1 = Path.Combine(_tempDir, "movie_one.mp4");
        var file2 = Path.Combine(_tempDir, "movie_two.mp4");
        File.WriteAllText(file1, "dummy1");
        File.WriteAllText(file2, "dummy2");

        var playerService = new AsyncControllablePlayerService();
        var firstOpenGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        playerService.OnOpenAsync = (_, callIndex) => callIndex == 1
            ? firstOpenGate.Task
            : Task.FromResult(true);

        using var vm = new PlayerViewModel(
            playerService,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance);

        var firstInit = vm.InitializeAsync(file1);
        await playerService.OpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await vm.InitializeAsync(file2);
        firstOpenGate.TrySetResult(false);
        await firstInit;

        Assert.Equal(2, playerService.OpenCallCount);
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorMessage);
    }
}
