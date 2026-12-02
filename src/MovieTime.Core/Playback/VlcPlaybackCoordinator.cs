using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MovieTime.Core.Playback;

/// <summary>
/// Result of an asynchronous engine initialization attempt managed by <see cref="VlcPlaybackCoordinator{TEngine}"/>.
/// </summary>
public readonly record struct EngineInitResult<TEngine>(
    TEngine Engine,
    bool ReusedExisting,
    bool UsedWarmup,
    bool HasSwapChain) where TEngine : class, IDisposable;

/// <summary>
/// Result of a serialized playback open request.
/// </summary>
public readonly record struct OpenExecutionResult(
    bool Succeeded,
    bool WasCanceled);

/// <summary>
/// Coordinates off-UI-thread engine prewarming, WinUI swapchain readiness,
/// serialized LibVLC lifecycle initialization, and latest-wins media open cancellation.
/// </summary>
/// <remarks>
/// Lock ordering invariant: <c>_playbackGate</c> may be acquired around <c>_engineGate</c>,
/// never the reverse. <c>_stateLock</c> is only held for short in-memory state updates
/// and is never held across native calls, I/O, awaits, or UI dispatcher invocations.
/// </remarks>
public sealed class VlcPlaybackCoordinator<TEngine> : IDisposable where TEngine : class, IDisposable
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _playbackGate = new(1, 1);
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private TEngine? _engine;
    private IDisposable? _warmupInstance;
    private Task? _prewarmTask;

    private bool _surfaceAttached;
    private string[]? _swapChainOptions;
    private bool _hasSwapChainOptions;
    private string[]? _engineSwapChainOptions;
    private bool _engineHasSwapChain;
    private TaskCompletionSource<string[]?> _swapChainReadyTcs = NewSwapChainTcs();

    private CancellationTokenSource? _activeOpenCts;
    private long _openGeneration;
    private bool _isDisposed;

    public bool IsInitialized
    {
        get
        {
            lock (_stateLock)
            {
                return !_isDisposed && _engine != null;
            }
        }
    }

    public bool HasSwapChainOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _hasSwapChainOptions;
            }
        }
    }

    public bool IsPrewarmed
    {
        get
        {
            lock (_stateLock)
            {
                return _warmupInstance != null || _engine != null;
            }
        }
    }

    public TEngine? CurrentEngine
    {
        get
        {
            lock (_stateLock)
            {
                return _isDisposed ? null : _engine;
            }
        }
    }

    public string[]? CurrentSwapChainOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _swapChainOptions?.ToArray();
            }
        }
    }

    /// <summary>
    /// Prewarms native plugin discovery on a background thread without blocking UI startup.
    /// Idempotent across concurrent or repeated invocations.
    /// </summary>
    public Task PrewarmAsync(Func<IDisposable?> warmupFactory)
    {
        ArgumentNullException.ThrowIfNull(warmupFactory);

        lock (_stateLock)
        {
            if (_isDisposed || _engine != null || _warmupInstance != null)
            {
                return Task.CompletedTask;
            }

            if (_prewarmTask != null && !_prewarmTask.IsCompleted)
            {
                return _prewarmTask;
            }

            _prewarmTask = Task.Run(async () =>
            {
                bool gateAcquired = false;
                try
                {
                    await _engineGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    gateAcquired = true;

                    lock (_stateLock)
                    {
                        if (_isDisposed || _engine != null || _warmupInstance != null)
                        {
                            return;
                        }
                    }

                    var warmup = warmupFactory();
                    if (warmup == null)
                    {
                        return;
                    }

                    bool keepWarmup;
                    lock (_stateLock)
                    {
                        keepWarmup = !_isDisposed && _engine == null && _warmupInstance == null;
                        if (keepWarmup)
                        {
                            _warmupInstance = warmup;
                        }
                    }

                    if (!keepWarmup)
                    {
                        warmup.Dispose();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Disposed during startup prewarm.
                }
                finally
                {
                    if (gateAcquired)
                    {
                        _engineGate.Release();
                    }
                }
            });

            return _prewarmTask;
        }
    }

    /// <summary>
    /// Marks that a render surface is attached and prepares a swapchain readiness signal if needed.
    /// </summary>
    public void AttachSurface()
    {
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return;
            }

            _surfaceAttached = true;
            if (!_hasSwapChainOptions && _swapChainReadyTcs.Task.IsCompleted)
            {
                _swapChainReadyTcs = NewSwapChainTcs();
            }
        }
    }

    /// <summary>
    /// Records WinUI SwapChain options from the UI thread and wakes any background waiters asynchronously.
    /// Never invokes native creation or acquires blocking gates synchronously.
    /// </summary>
    public void NotifySwapChainReady(string[]? swapChainOptions)
    {
        var copy = swapChainOptions != null && swapChainOptions.Length > 0
            ? swapChainOptions.ToArray()
            : null;

        TaskCompletionSource<string[]?>? toComplete = null;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return;
            }

            _surfaceAttached = true;
            _swapChainOptions = copy;
            _hasSwapChainOptions = copy != null;

            if (_swapChainReadyTcs.Task.IsCompleted)
            {
                _swapChainReadyTcs = NewSwapChainTcs();
            }
            toComplete = _swapChainReadyTcs;
        }

        toComplete.TrySetResult(copy);
    }

    /// <summary>
    /// Clears stale swapchain options when the visual surface unloads so a future load awaits fresh pointers.
    /// </summary>
    public void NotifySwapChainUnloaded()
    {
        TaskCompletionSource<string[]?>? oldTcs = null;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return;
            }

            _hasSwapChainOptions = false;
            _swapChainOptions = null;
            oldTcs = _swapChainReadyTcs;
            _swapChainReadyTcs = NewSwapChainTcs();
        }

        oldTcs.TrySetResult(null);
    }

    /// <summary>
    /// Waits asynchronously (off any UI SynchronizationContext) until swapchain options arrive or timeout elapses.
    /// Returns immediately if no UI surface is attached or swapchain options are already available.
    /// </summary>
    public async Task<string[]?> WaitForSwapChainReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task<string[]?> waitTask;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(VlcPlaybackCoordinator<TEngine>));
            }

            if (_hasSwapChainOptions && _swapChainOptions != null)
            {
                return _swapChainOptions.ToArray();
            }

            if (!_surfaceAttached)
            {
                return null;
            }

            waitTask = _swapChainReadyTcs.Task;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var delayTask = Task.Delay(timeout, linkedCts.Token);
        var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);

        linkedCts.Token.ThrowIfCancellationRequested();

        if (completed == waitTask)
        {
            linkedCts.Cancel();
            return await waitTask.ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            return _swapChainOptions?.ToArray();
        }
    }

    /// <summary>
    /// Initializes or upgrades the underlying engine strictly on a background worker thread,
    /// reusing prewarmed plugin discovery and preserving existing sessions when swapchain options match.
    /// </summary>
    public Task<EngineInitResult<TEngine>> EnsureEngineInitializedAsync(
        Func<string[]?, TEngine> engineFactory,
        Action<TEngine>? disposeEngine = null,
        bool forceRecreate = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engineFactory);

        return Task.Run(async () =>
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
            bool gateAcquired = false;

            try
            {
                await _engineGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                gateAcquired = true;

                TEngine? oldEngine = null;
                IDisposable? warmup = null;
                string[]? targetOptions = null;
                bool targetHasSwapChain = false;

                lock (_stateLock)
                {
                    if (_isDisposed)
                    {
                        throw new ObjectDisposedException(nameof(VlcPlaybackCoordinator<TEngine>));
                    }

                    targetOptions = _swapChainOptions?.ToArray();
                    targetHasSwapChain = _hasSwapChainOptions && targetOptions is { Length: > 0 };

                    bool needsUpgradeOrReset = forceRecreate
                        || _engine == null
                        || (targetHasSwapChain && (!_engineHasSwapChain || !AreOptionsEqual(_engineSwapChainOptions, targetOptions)));

                    if (!needsUpgradeOrReset && _engine != null)
                    {
                        return new EngineInitResult<TEngine>(_engine, ReusedExisting: true, UsedWarmup: false, HasSwapChain: _engineHasSwapChain);
                    }

                    oldEngine = _engine;
                    _engine = null;
                    _engineHasSwapChain = false;
                    _engineSwapChainOptions = null;

                    warmup = _warmupInstance;
                    _warmupInstance = null;
                }

                // Tear down prior engine BEFORE creating a replacement sharing the same swapchain.
                if (oldEngine != null)
                {
                    if (disposeEngine != null)
                    {
                        disposeEngine(oldEngine);
                    }
                    else
                    {
                        oldEngine.Dispose();
                    }
                }

                TEngine? created = null;
                try
                {
                    created = engineFactory(targetOptions);
                    if (created == null)
                    {
                        throw new InvalidOperationException("Engine factory returned null.");
                    }

                    bool commitCreated;
                    lock (_stateLock)
                    {
                        commitCreated = !_isDisposed;
                        if (commitCreated)
                        {
                            _engine = created;
                            _engineHasSwapChain = targetHasSwapChain;
                            _engineSwapChainOptions = targetOptions?.ToArray();
                        }
                    }

                    if (!commitCreated)
                    {
                        if (disposeEngine != null)
                        {
                            disposeEngine(created);
                        }
                        else
                        {
                            created.Dispose();
                        }
                        throw new ObjectDisposedException(nameof(VlcPlaybackCoordinator<TEngine>));
                    }

                    return new EngineInitResult<TEngine>(created, ReusedExisting: false, UsedWarmup: warmup != null, HasSwapChain: targetHasSwapChain);
                }
                finally
                {
                    // Release temporary warmup handle only AFTER real engine retains LibVLC module bank.
                    warmup?.Dispose();
                }
            }
            finally
            {
                if (gateAcquired)
                {
                    _engineGate.Release();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Cancels any previous queued or waiting open request so superseded calls exit cleanly without overlapping playback.
    /// </summary>
    public void CancelPendingOpen()
    {
        CancellationTokenSource? toCancel;
        lock (_stateLock)
        {
            _openGeneration++;
            toCancel = _activeOpenCts;
            _activeOpenCts = null;
        }

        CancelOnly(toCancel);
    }

    /// <summary>
    /// Executes an open workflow on a background thread under <c>_playbackGate</c>,
    /// automatically cancelling older in-flight open requests so only the latest open runs.
    /// </summary>
    public Task<OpenExecutionResult> ExecuteOpenAsync(
        Func<CancellationToken, Task<bool>> openAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openAction);

        long myGeneration;
        CancellationTokenSource? previousCts;
        CancellationTokenSource? myCts;
        CancellationToken token;

        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return Task.FromResult(new OpenExecutionResult(Succeeded: false, WasCanceled: true));
            }

            myGeneration = ++_openGeneration;
            previousCts = _activeOpenCts;
            myCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
            _activeOpenCts = myCts;
            token = myCts.Token;
        }

        CancelOnly(previousCts);

        return Task.Run(async () =>
        {
            bool gateAcquired = false;
            try
            {
                token.ThrowIfCancellationRequested();
                await _playbackGate.WaitAsync(token).ConfigureAwait(false);
                gateAcquired = true;

                if (!IsCurrentGeneration(myGeneration) || token.IsCancellationRequested)
                {
                    return new OpenExecutionResult(Succeeded: false, WasCanceled: true);
                }

                var succeeded = await openAction(token).ConfigureAwait(false);
                return new OpenExecutionResult(succeeded, WasCanceled: false);
            }
            catch (OperationCanceledException)
            {
                return new OpenExecutionResult(Succeeded: false, WasCanceled: true);
            }
            catch (ObjectDisposedException)
            {
                return new OpenExecutionResult(Succeeded: false, WasCanceled: true);
            }
            finally
            {
                if (gateAcquired)
                {
                    _playbackGate.Release();
                }

                ClearAndDisposeOpenCts(myGeneration, myCts);
            }
        });
    }

    /// <summary>
    /// Executes a playback operation serialized under <c>_playbackGate</c> on a background worker thread.
    /// </summary>
    public Task<bool> ExecuteSerializedAsync(
        Func<TEngine?, CancellationToken, Task<bool>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        return Task.Run(async () =>
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
            bool gateAcquired = false;
            try
            {
                await _playbackGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                gateAcquired = true;
                var engine = CurrentEngine;
                if (_isDisposed)
                {
                    return false;
                }

                return await action(engine, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                if (gateAcquired)
                {
                    _playbackGate.Release();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Cancels any pending open and executes stop safely off the UI thread under <c>_playbackGate</c>.
    /// </summary>
    public Task StopAsync(Func<TEngine?, Task> stopAction)
    {
        ArgumentNullException.ThrowIfNull(stopAction);
        CancelPendingOpen();

        return Task.Run(async () =>
        {
            bool gateAcquired = false;
            try
            {
                await _playbackGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                gateAcquired = true;
                var engine = CurrentEngine;
                if (_isDisposed)
                {
                    return;
                }

                await stopAction(engine).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Coordinator disposed before stop ran.
            }
            finally
            {
                if (gateAcquired)
                {
                    _playbackGate.Release();
                }
            }
        });
    }

    /// <summary>
    /// Enqueues a serialized fire-and-forget transport command (Play/Pause/Toggle) off the UI thread.
    /// </summary>
    public Task ExecuteControlAsync(Action<TEngine?> controlAction)
    {
        ArgumentNullException.ThrowIfNull(controlAction);

        return Task.Run(async () =>
        {
            bool gateAcquired = false;
            try
            {
                await _playbackGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                gateAcquired = true;
                var engine = CurrentEngine;
                if (_isDisposed)
                {
                    return;
                }

                controlAction(engine);
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
            finally
            {
                if (gateAcquired)
                {
                    _playbackGate.Release();
                }
            }
        });
    }

    public void Dispose()
    {
        CancellationTokenSource? openCts;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _openGeneration++;
            openCts = _activeOpenCts;
            _activeOpenCts = null;
        }

        CancelOnly(openCts);
        try { _disposeCts.Cancel(); } catch { }

        bool playbackHeld = false;
        bool engineHeld = false;
        try
        {
            playbackHeld = _playbackGate.Wait(2000);
            engineHeld = _engineGate.Wait(2000);

            TEngine? engine;
            IDisposable? warmup;
            lock (_stateLock)
            {
                engine = _engine;
                _engine = null;
                warmup = _warmupInstance;
                _warmupInstance = null;
            }

            warmup?.Dispose();
            engine?.Dispose();
        }
        finally
        {
            if (engineHeld) _engineGate.Release();
            if (playbackHeld) _playbackGate.Release();
            _disposeCts.Dispose();
            _engineGate.Dispose();
            _playbackGate.Dispose();
        }
    }

    private bool IsCurrentGeneration(long generation)
    {
        lock (_stateLock)
        {
            return !_isDisposed && _openGeneration == generation;
        }
    }

    private void ClearAndDisposeOpenCts(long generation, CancellationTokenSource cts)
    {
        lock (_stateLock)
        {
            if (_openGeneration == generation && ReferenceEquals(_activeOpenCts, cts))
            {
                _activeOpenCts = null;
            }
        }

        try { cts.Dispose(); } catch { }
    }

    private static void CancelOnly(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
    }

    private static TaskCompletionSource<string[]?> NewSwapChainTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool AreOptionsEqual(string[]? left, string[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;
        return left.SequenceEqual(right, StringComparer.Ordinal);
    }
}
