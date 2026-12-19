using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Platforms.Windows;
using LibVLCSharp.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using MovieTime.Core.Playback;
using MovieTime.Core.Streaming;

namespace MovieTime.App.Services;

/// <summary>
/// Hardware-accelerated video playback service wrapping LibVLC and LibVLCSharp.WinUI.
/// Renders directly into a native WinUI 3 VideoView using Direct3D11 swap chains while keeping
/// all expensive native initialization and media lifecycle calls off the UI thread.
/// </summary>
public sealed class VlcPlayerService : IVlcPlayerService
{
    private static readonly TimeSpan SwapChainWaitTimeout = TimeSpan.FromSeconds(5);
    private const int MaxNativeDiagnosticLogsPerSession = 150;

    private readonly ILogger<VlcPlayerService> _logger;
    private readonly ISubtitleSettingsService? _subtitleSettingsService;
    private static readonly object CoreInitLock = new();
    private static bool _coreInitialized;

    private readonly VlcPlaybackCoordinator<NativeVlcSession> _coordinator = new();
    private readonly object _seekLock = new();
    private readonly object _tracksLock = new();
    private readonly object _mediaLock = new();

    private long _pendingSeekTimeMs = -1;
    private bool _isSeekWorkerRunning;

    private Media? _currentMedia;
    private volatile VideoView? _attachedVideoView;
    private string? _currentFilePath;
    private volatile bool _onlineSession;
    private readonly OnlinePlaybackMonitor _onlineMonitor = new();
    public OnlinePlaybackMeasurements? OnlineMeasurements => _onlineSession ? _onlineMonitor.Snapshot() : null;
    private string? _externalAudioPath;
    private string? _externalSubtitlePath;
    private long _audioDelayMs;
    private SubtitleSettings _subtitleSettings;

    private Stopwatch? _activeOpenStopwatch;
    private int _firstPlayingLogged;
    private int _nativeLogCount;

    private PlayerState _state = PlayerState.Idle;
    private long _positionMs;
    private long _durationMs;
    private float _positionRatio;
    private int _volume = 100;
    private int _previousVolume = 100;
    private bool _isMuted;
    private bool _isApplyingSubtitleSettings;
    private float _playbackRate = 1.0f;
    private bool _isDisposed;

    private sealed class NativeVlcSession : IDisposable
    {
        private readonly EventHandler<LogEventArgs>? _logHandler;
        private int _disposed;

        public LibVLC LibVlc { get; }
        public MediaPlayer MediaPlayer { get; }

        public NativeVlcSession(LibVLC libVlc, MediaPlayer mediaPlayer, EventHandler<LogEventArgs>? logHandler)
        {
            LibVlc = libVlc;
            MediaPlayer = mediaPlayer;
            _logHandler = logHandler;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_logHandler != null)
            {
                try { LibVlc.Log -= _logHandler; } catch { }
            }

            try
            {
                if (MediaPlayer.IsPlaying)
                {
                    MediaPlayer.Stop();
                }
            }
            catch { }

            try { MediaPlayer.Dispose(); } catch { }
            try { LibVlc.Dispose(); } catch { }
        }
    }

    private MediaPlayer? ActiveMediaPlayer => _coordinator.CurrentEngine?.MediaPlayer;

    public bool IsInitialized => _coordinator.IsInitialized;

    public PlayerState State
    {
        get => _state;
        private set
        {
            if (_state != value)
            {
                _state = value;
                StateChanged?.Invoke(_state);
            }
        }
    }

    public bool IsPlaying => State == PlayerState.Playing;
    public bool IsSeekable => ActiveMediaPlayer?.IsSeekable == true;

    public long PositionMs
    {
        get => _positionMs;
        private set => _positionMs = value;
    }

    public long DurationMs
    {
        get => _durationMs;
        private set => _durationMs = value;
    }

    public float PositionRatio
    {
        get => _positionRatio;
        private set => _positionRatio = value;
    }

    public int Volume
    {
        get => _volume;
        private set => _volume = value;
    }

    public bool IsMuted
    {
        get => _isMuted;
        private set => _isMuted = value;
    }

    public float PlaybackRate
    {
        get => _playbackRate;
        private set => _playbackRate = value;
    }

    public IReadOnlyList<PlayerTrackInfo> AudioTracks { get; private set; } = Array.Empty<PlayerTrackInfo>();
    public IReadOnlyList<PlayerTrackInfo> SubtitleTracks { get; private set; } = Array.Empty<PlayerTrackInfo>();

    public int CurrentAudioTrackId => ActiveMediaPlayer?.AudioTrack ?? -1;
    public int CurrentSubtitleTrackId => ActiveMediaPlayer?.Spu ?? -1;

    public string? ExternalAudioPath => _externalAudioPath;
    public string? ExternalSubtitlePath => _externalSubtitlePath;
    public long AudioDelayMs
    {
        get
        {
            var mp = ActiveMediaPlayer;
            return mp != null ? mp.AudioDelay / 1000 : _audioDelayMs;
        }
    }

    public SubtitleSettings CurrentSubtitleSettings => _subtitleSettings.Clone();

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

    public VlcPlayerService(
        ISubtitleSettingsService? subtitleSettingsService = null,
        ILogger<VlcPlayerService>? logger = null)
    {
        _subtitleSettingsService = subtitleSettingsService;
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? new SubtitleSettings();
        _logger = logger ?? NullLogger<VlcPlayerService>.Instance;
    }

    /// <summary>
    /// Prewarms LibVLC native binary loading and module bank discovery on a background thread
    /// so the first video playback request avoids synchronous cold DLL scanning.
    /// </summary>
    public Task PrewarmAsync()
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        return _coordinator.PrewarmAsync(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                _logger.LogInformation("[Playback] Background LibVLC prewarm starting on thread {ThreadId}.", Environment.CurrentManagedThreadId);
                EnsureNativeCoreInitialized();
                var coreMs = sw.ElapsedMilliseconds;

                // Silent dummy instance warms the native plugin module bank without touching audio/video outputs.
                var warmup = new LibVLC(
                    "--no-osd",
                    "--no-video-title-show",
                    "--no-audio",
                    "--vout=vdummy",
                    "--aout=adummy",
                    "--no-stats");

                _logger.LogInformation(
                    "[Playback] Background LibVLC prewarm completed in {TotalMs}ms (Core.Initialize={CoreMs}ms).",
                    sw.ElapsedMilliseconds,
                    coreMs);
                return warmup;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Playback] Background LibVLC prewarm failed after {ElapsedMs}ms; initialization will retry on demand.", sw.ElapsedMilliseconds);
                return null;
            }
        });
    }

    /// <summary>
    /// Attaches the native WinUI 3 VideoView swap chain surface to the underlying LibVLC player.
    /// Captures Direct3D11 swap chain options without blocking the UI thread.
    /// </summary>
    /// <remarks>
    /// Each playback window owns one surface and one LibVLC instance. The surface options must be
    /// known before the instance is created, otherwise LibVLC falls back to a standalone Direct3D11
    /// output window instead of rendering inside the window's VideoView.
    /// </remarks>
    public void AttachVideoView(VideoView videoView)
    {
        if (_isDisposed)
        {
            throw new ObjectDisposedException(nameof(VlcPlayerService));
        }

        ArgumentNullException.ThrowIfNull(videoView);

        if (ReferenceEquals(_attachedVideoView, videoView))
        {
            return;
        }

        if (_attachedVideoView != null)
        {
            _attachedVideoView.Initialized -= OnVideoViewInitialized;
            _attachedVideoView.Unloaded -= OnVideoViewUnloaded;
        }

        _attachedVideoView = videoView;
        _coordinator.AttachSurface();

        _attachedVideoView.Initialized -= OnVideoViewInitialized;
        _attachedVideoView.Initialized += OnVideoViewInitialized;
        _attachedVideoView.Unloaded -= OnVideoViewUnloaded;
        _attachedVideoView.Unloaded += OnVideoViewUnloaded;

        // A window whose content is already visible when it is first laid out (every secondary
        // playback window) can create its swap chain before this service is attached, so the
        // Initialized event is never observed. Read the existing options directly in that case.
        CaptureExistingSwapChainOptions(videoView);

        var mp = ActiveMediaPlayer;
        if (mp != null)
        {
            AttachMediaPlayerToVideoView(videoView, mp);
        }

        _logger.LogInformation("[Playback] Attached VideoView to VlcPlayerService; subscribed to Initialized/Unloaded.");
    }

    /// <summary>
    /// Records swap chain options from a surface that already created its swap chain before this
    /// service attached to it, so the engine is still created bound to that surface.
    /// </summary>
    private void CaptureExistingSwapChainOptions(VideoView videoView)
    {
        if (_coordinator.HasSwapChainOptions)
        {
            return;
        }

        string[] options;
        try
        {
            options = videoView.SwapChainOptions;
        }
        catch (InvalidOperationException)
        {
            // The surface has not created its swap chain yet; OnVideoViewInitialized delivers it.
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Playback] Could not read swap chain options from an already initialized VideoView.");
            return;
        }

        if (options is { Length: > 0 })
        {
            _logger.LogInformation(
                "[Playback] Captured {Count} existing VideoView swap chain option(s) on attach; the engine will render into this surface.",
                options.Length);
            _coordinator.NotifySwapChainReady(options);
        }
    }

    private void OnVideoViewInitialized(object? sender, InitializedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        var options = e.SwapChainOptions;
        _logger.LogInformation(
            "[Playback] VideoView.Initialized received on UI thread with {Count} swapchain option(s).",
            options?.Length ?? 0);

        // Record swapchain options immediately and return from the UI event handler without any native blocking calls.
        _coordinator.NotifySwapChainReady(options);
        _ = EnsureInitializedWithSwapChainAsync(CancellationToken.None);
    }

    private void OnVideoViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _logger.LogDebug("[Playback] VideoView.Unloaded raised; marking swapchain options invalidated.");
        _coordinator.NotifySwapChainUnloaded();
    }

    private Task<EngineInitResult<NativeVlcSession>> EnsureInitializedWithSwapChainAsync(
        CancellationToken cancellationToken,
        bool forceRecreate = false)
    {
        return _coordinator.EnsureEngineInitializedAsync(
            swapChainOptions => CreateNativeSession(swapChainOptions),
            DisposeNativeSession,
            forceRecreate: forceRecreate,
            cancellationToken: cancellationToken);
    }

    private void EnsureNativeCoreInitialized()
    {
        lock (CoreInitLock)
        {
            if (_coreInitialized)
            {
                return;
            }

            var coreSw = Stopwatch.StartNew();
            LibVLCSharp.Shared.Core.Initialize();
            _coreInitialized = true;
            _logger.LogInformation(
                "[Playback] LibVLCSharp Core.Initialize() finished in {ElapsedMs}ms on thread {ThreadId}.",
                coreSw.ElapsedMilliseconds,
                Environment.CurrentManagedThreadId);
        }
    }

    private NativeVlcSession CreateNativeSession(string[]? swapChainOptions)
    {
        var sw = Stopwatch.StartNew();
        EnsureNativeCoreInitialized();

        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings ?? new SubtitleSettings();
        var options = BuildLibVlcOptions(swapChainOptions, _subtitleSettings);

        if (swapChainOptions is { Length: > 0 })
        {
            _logger.LogInformation(
                "[Playback] Creating LibVLC with WinUI 3 Direct3D11 swapchain options on background thread {ThreadId}: {Options}",
                Environment.CurrentManagedThreadId,
                string.Join(" ", swapChainOptions));
        }
        else
        {
            _logger.LogWarning(
                "[Playback] Creating LibVLC without WinUI swapchain options on background thread {ThreadId}.",
                Environment.CurrentManagedThreadId);
        }

        Interlocked.Exchange(ref _nativeLogCount, 0);
        var libVlcStartMs = sw.ElapsedMilliseconds;
        var libVlc = new LibVLC(options.ToArray());
        libVlc.Log += OnLibVlcLog;
        var libVlcCreatedMs = sw.ElapsedMilliseconds - libVlcStartMs;

        var mpStartMs = sw.ElapsedMilliseconds;
        var mp = new MediaPlayer(libVlc)
        {
            Volume = _volume,
            Mute = _isMuted
        };
        var mpCreatedMs = sw.ElapsedMilliseconds - mpStartMs;

        HookMediaPlayerEvents(mp);

        var session = new NativeVlcSession(libVlc, mp, OnLibVlcLog);
        AttachMediaPlayerToVideoView(_attachedVideoView, mp);

        _logger.LogInformation(
            "[Playback] LibVLC session created off UI thread (LibVLC={LibVlcMs}ms, MediaPlayer={MpMs}ms, Total={TotalMs}ms).",
            libVlcCreatedMs,
            mpCreatedMs,
            sw.ElapsedMilliseconds);

        return session;
    }

    private void DisposeNativeSession(NativeVlcSession session)
    {
        UnhookMediaPlayerEvents(session.MediaPlayer);
        session.Dispose();
    }

    private static List<string> BuildLibVlcOptions(string[]? swapChainOptions, SubtitleSettings settings)
    {
        // Strict local-only parameters: disable OSD title overlay, optimize local buffering, keep hardware decoding enabled.
        var optionsList = new List<string>
        {
            "--no-osd",
            "--no-video-title-show",
            "--file-caching=300",
            "--disc-caching=300",
            "--network-caching=0",
            "--no-stats",
            "--drop-late-frames",
            "--skip-frames"
        };

        if (swapChainOptions is { Length: > 0 })
        {
            optionsList.AddRange(swapChainOptions);
        }

        optionsList.Add($"--freetype-fontsize={settings.GetFontSizePoints()}");
        optionsList.Add($"--freetype-color={settings.GetColorRgb()}");
        optionsList.Add($"--freetype-outline-thickness={settings.GetOutlineThickness()}");
        optionsList.Add("--freetype-outline-color=0");
        optionsList.Add($"--freetype-background-opacity={settings.GetBackgroundOpacity()}");
        optionsList.Add("--freetype-background-color=0");
        optionsList.Add($"--sub-margin={settings.GetSubMarginPixels()}");
        return optionsList;
    }

    private void AttachMediaPlayerToVideoView(VideoView? videoView, MediaPlayer mp)
    {
        if (videoView == null) return;

        var dispatcher = videoView.DispatcherQueue;
        if (dispatcher != null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() =>
            {
                if (!_isDisposed && videoView.MediaPlayer != mp)
                {
                    videoView.MediaPlayer = mp;
                }
            });
        }
        else if (!_isDisposed && videoView.MediaPlayer != mp)
        {
            videoView.MediaPlayer = mp;
        }
    }

    private void OnLibVlcLog(object? sender, LogEventArgs e)
    {
        if (_isDisposed || _onlineSession) return;

        var module = e.Module ?? string.Empty;
        bool isRelevantModule = module.Contains("direct3d11", StringComparison.OrdinalIgnoreCase)
            || module.Contains("d3d11", StringComparison.OrdinalIgnoreCase)
            || module.Contains("dxva2", StringComparison.OrdinalIgnoreCase)
            || module.Contains("avcodec", StringComparison.OrdinalIgnoreCase)
            || module.Contains("freetype", StringComparison.OrdinalIgnoreCase)
            || module.Contains("mmdevice", StringComparison.OrdinalIgnoreCase);

        if (e.Level != LibVLCSharp.Shared.LogLevel.Error
            && e.Level != LibVLCSharp.Shared.LogLevel.Warning
            && !isRelevantModule)
        {
            return;
        }

        var count = Interlocked.Increment(ref _nativeLogCount);
        if (count > MaxNativeDiagnosticLogsPerSession && e.Level != LibVLCSharp.Shared.LogLevel.Error)
        {
            return;
        }

        if (e.Level == LibVLCSharp.Shared.LogLevel.Error)
        {
            _logger.LogWarning("[LibVLC][ERR][{Module}] {Message}", module, e.Message);
        }
        else if (e.Level == LibVLCSharp.Shared.LogLevel.Warning)
        {
            _logger.LogDebug("[LibVLC][WRN][{Module}] {Message}", module, e.Message);
        }
        else
        {
            _logger.LogDebug("[LibVLC][{Module}] {Message}", module, e.Message);
        }
    }

    private void HookMediaPlayerEvents(MediaPlayer mp)
    {
        mp.Playing += OnPlaying;
        mp.Buffering += OnBuffering;
        mp.Paused += OnPaused;
        mp.Stopped += OnStopped;
        mp.EndReached += OnEndReached;
        mp.EncounteredError += OnEncounteredError;
        mp.TimeChanged += OnTimeChanged;
        mp.LengthChanged += OnLengthChanged;
        mp.PositionChanged += OnPositionChanged;
        mp.ESAdded += OnTracksUpdated;
        mp.ESDeleted += OnTracksUpdated;
        mp.ESSelected += OnTracksUpdated;
        mp.Muted += OnPlayerMuted;
        mp.Unmuted += OnPlayerUnmuted;
        mp.VolumeChanged += OnPlayerVolumeChanged;
    }

    private void UnhookMediaPlayerEvents(MediaPlayer mp)
    {
        mp.Playing -= OnPlaying;
        mp.Buffering -= OnBuffering;
        mp.Paused -= OnPaused;
        mp.Stopped -= OnStopped;
        mp.EndReached -= OnEndReached;
        mp.EncounteredError -= OnEncounteredError;
        mp.TimeChanged -= OnTimeChanged;
        mp.LengthChanged -= OnLengthChanged;
        mp.PositionChanged -= OnPositionChanged;
        mp.ESAdded -= OnTracksUpdated;
        mp.ESDeleted -= OnTracksUpdated;
        mp.ESSelected -= OnTracksUpdated;
        mp.Muted -= OnPlayerMuted;
        mp.Unmuted -= OnPlayerUnmuted;
        mp.VolumeChanged -= OnPlayerVolumeChanged;
    }

    private void OnPlayerMuted(object? sender, EventArgs e)
    {
        if (_isApplyingSubtitleSettings) return;
        _isMuted = true;
        VolumeChanged?.Invoke(_volume, _isMuted);
    }

    private void OnPlayerUnmuted(object? sender, EventArgs e)
    {
        if (_isApplyingSubtitleSettings) return;
        _isMuted = false;
        VolumeChanged?.Invoke(_volume, _isMuted);
    }

    private void OnPlayerVolumeChanged(object? sender, MediaPlayerVolumeChangedEventArgs e)
    {
        if (_isApplyingSubtitleSettings) return;
        _volume = Math.Clamp((int)Math.Round(e.Volume * 100), 0, 200);
        VolumeChanged?.Invoke(_volume, _isMuted);
    }

    public Task<bool> OpenMediaAsync(string filePath, long startPositionMs = 0) =>
        OpenMediaCoreAsync(filePath, startPositionMs, httpHeaders: null, isOnline: false);

    public Task<bool> OpenOnlineMediaAsync(Uri playbackUri, IReadOnlyDictionary<string, string> httpHeaders) =>
        OpenOnlineCoreAsync(playbackUri, httpHeaders, OnlineMediaKind.Progressive);

    public Task<bool> OpenOnlineMediaAsync(OnlineMediaSource source, long startPositionMs = 0) =>
        OnlineAddressPolicy.TryParse(source.PlaybackUrl, out var uri)
            ? OpenOnlineCoreAsync(uri, source.HttpHeaders, source.Kind, source.IsLive == true ? 0 : startPositionMs)
            : Task.FromResult(false);

    private Task<bool> OpenOnlineCoreAsync(Uri playbackUri, IReadOnlyDictionary<string, string> httpHeaders, OnlineMediaKind kind, long startPositionMs = 0) =>
        OnlineAddressPolicy.IsWebAddress(playbackUri)
            ? OpenMediaCoreAsync(playbackUri.AbsoluteUri, startPositionMs, httpHeaders, isOnline: true, networkCache: OnlinePlaybackPolicy.NetworkCacheMilliseconds(kind))
            : Task.FromResult(false);

    private async Task<bool> OpenMediaCoreAsync(
        string filePath,
        long startPositionMs,
        IReadOnlyDictionary<string, string>? httpHeaders,
        bool isOnline,
        int networkCache = 0)
    {
        if (_isDisposed)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            _logger.LogWarning("[Playback] Requested media file path is empty.");
            State = PlayerState.Error;
            PlaybackError?.Invoke("Media file path is invalid.");
            return false;
        }

        var requestSw = Stopwatch.StartNew();
        var logName = isOnline ? "online stream" : Path.GetFileName(filePath);
        _logger.LogInformation(
            "[Playback] OpenMediaAsync requested for '{File}' (StartPos={StartMs}ms, HasSwapChain={HasSwapChain}, Prewarmed={Prewarmed}).",
            logName,
            startPositionMs,
            _coordinator.HasSwapChainOptions,
            _coordinator.IsPrewarmed);

        try
        {
            var execResult = await _coordinator.ExecuteOpenAsync(async ct =>
            {
                if (!isOnline && !File.Exists(filePath))
                {
                    _logger.LogWarning("[Playback] Requested media file does not exist on disk: {Path}", filePath);
                    State = PlayerState.Error;
                    PlaybackError?.Invoke($"Media file does not exist: {Path.GetFileName(filePath)}");
                    return false;
                }

                _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings ?? new SubtitleSettings();

                if (!_coordinator.HasSwapChainOptions)
                {
                    var waitSw = Stopwatch.StartNew();
                    _logger.LogInformation("[Playback] Waiting off UI thread for VideoView SwapChain readiness...");
                    var swapOpts = await _coordinator.WaitForSwapChainReadyAsync(SwapChainWaitTimeout, ct).ConfigureAwait(false);
                    _logger.LogInformation(
                        "[Playback] SwapChain wait finished in {WaitMs}ms (Ready={Ready}).",
                        waitSw.ElapsedMilliseconds,
                        swapOpts is { Length: > 0 });
                }

                ct.ThrowIfCancellationRequested();

                var initResult = await EnsureInitializedWithSwapChainAsync(ct).ConfigureAwait(false);
                _logger.LogInformation(
                    "[Playback] Engine ready in {ElapsedMs}ms (Reused={Reused}, UsedWarmup={UsedWarmup}, HasSwapChain={HasSwapChain}).",
                    requestSw.ElapsedMilliseconds,
                    initResult.ReusedExisting,
                    initResult.UsedWarmup,
                    initResult.HasSwapChain);

                ct.ThrowIfCancellationRequested();
                return OpenAndStartOnSession(initResult.Engine, filePath, startPositionMs, requestSw, isOnline, httpHeaders, networkCache);
            }).ConfigureAwait(false);

            if (execResult.WasCanceled)
            {
                _logger.LogInformation(
                    "[Playback] OpenMediaAsync superseded or canceled after {ElapsedMs}ms for '{File}'.",
                    requestSw.ElapsedMilliseconds, logName);
                return false;
            }

            return execResult.Succeeded;
        }
        catch (Exception ex)
        {
            if (isOnline)
                _logger.LogWarning("[Playback] Online engine initialization failed ({FailureType}).", ex.GetType().Name);
            else
                _logger.LogError(ex, "[Playback] Unexpected error opening media file: {Path}", filePath);
            State = PlayerState.Error;
            PlaybackError?.Invoke(isOnline ? OnlineStreamException.Describe(OnlineStreamError.Playback) : $"Error opening media: {ex.Message}");
            return false;
        }
    }

    private bool OpenAndStartOnSession(
        NativeVlcSession session,
        string filePath,
        long startPositionMs,
        Stopwatch requestSw,
        bool isOnline,
        IReadOnlyDictionary<string, string>? httpHeaders,
        int networkCache = 0)
    {
        lock (_seekLock)
        {
            _pendingSeekTimeMs = -1;
        }

        _activeOpenStopwatch = requestSw;
        Interlocked.Exchange(ref _firstPlayingLogged, 0);

        State = PlayerState.Opening;

        var mp = session.MediaPlayer;
        if (mp.IsPlaying)
        {
            var stopSw = Stopwatch.StartNew();
            mp.Stop();
            _logger.LogDebug("[Playback] Stopped previous media in {ElapsedMs}ms before opening new media.", stopSw.ElapsedMilliseconds);
        }

        if (isOnline) _onlineSession = true; // Suppress native URL-bearing diagnostics before constructing media.
        _onlineMonitor.Reset();
        var media = new Media(session.LibVlc, filePath, isOnline ? FromType.FromLocation : FromType.FromPath);
        if (isOnline) media.AddOption($":network-caching={networkCache}");
        if (isOnline && httpHeaders != null)
        {
            foreach (var header in httpHeaders)
            {
                if (string.IsNullOrWhiteSpace(header.Value) || header.Value.Length > 4096 ||
                    header.Value.Contains('\r') || header.Value.Contains('\n') || header.Value.Contains('\0'))
                {
                    continue;
                }

                if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    media.AddOption($":http-user-agent={header.Value}");
                }
                else if (header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                         header.Key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                {
                    media.AddOption($":http-referrer={header.Value}");
                }
            }
        }

        if (startPositionMs > 1000)
        {
            var startSec = startPositionMs / 1000.0;
            media.AddOption(FormattableString.Invariant($":start-time={startSec:F3}"));
            _logger.LogInformation("[Playback] Configured start-time offset: {Seconds}s for {File}", startSec,
                isOnline ? "online stream" : Path.GetFileName(filePath));
        }

        lock (_mediaLock)
        {
            var previousMedia = _currentMedia;
            _currentMedia = media;
            _currentFilePath = filePath;
            mp.Media = media;
            previousMedia?.Dispose();
            _onlineSession = isOnline;
        }

        // Reset playback rate to 1.0x without acquiring external gates
        ApplyPlaybackRateCore(mp, 1.0f);

        var playSw = Stopwatch.StartNew();
        var playStarted = mp.Play();
        _logger.LogInformation(
            "[Playback] MediaPlayer.Play() returned {Started} in {PlayMs}ms (TotalElapsed={TotalMs}ms) for '{File}'.",
            playStarted,
            playSw.ElapsedMilliseconds,
            requestSw.ElapsedMilliseconds,
            isOnline ? "online stream" : Path.GetFileName(filePath));

        if (!playStarted)
        {
            _logger.LogError("[Playback] MediaPlayer.Play() returned false for {Media}.", isOnline ? "online stream" : filePath);
            State = PlayerState.Error;
            PlaybackError?.Invoke(isOnline ? OnlineStreamException.Describe(OnlineStreamError.Playback) : "Failed to start playback for this media file.");
            return false;
        }

        mp.Volume = _volume;
        mp.Mute = _isMuted;

        if (_audioDelayMs != 0)
        {
            mp.SetAudioDelay(_audioDelayMs * 1000);
        }

        return true;
    }

    public void Play()
    {
        if (_isDisposed) return;

        _ = _coordinator.ExecuteControlAsync(session =>
        {
            var mp = session?.MediaPlayer;
            if (mp != null && !mp.IsPlaying)
            {
                mp.Play();
            }
        });
    }

    public void Pause()
    {
        if (_isDisposed) return;

        _ = _coordinator.ExecuteControlAsync(session => PauseSessionCore(session));
    }

    private static void PauseSessionCore(NativeVlcSession? session)
    {
        var mp = session?.MediaPlayer;
        if (mp != null && mp.IsPlaying)
        {
            mp.Pause();
        }
    }

    public void TogglePlayPause()
    {
        if (_isDisposed) return;

        _ = _coordinator.ExecuteControlAsync(session =>
        {
            var mp = session?.MediaPlayer;
            if (mp == null) return;
            if (mp.IsPlaying)
            {
                mp.Pause();
            }
            else
            {
                mp.Play();
            }
        });
    }

    public void Stop()
    {
        if (_isDisposed) return;
        _ = StopAsync();
    }

    public Task StopAsync()
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        lock (_seekLock)
        {
            _pendingSeekTimeMs = -1;
        }

        return _coordinator.StopAsync(session =>
        {
            var mp = session?.MediaPlayer;
            if (mp == null)
            {
                State = PlayerState.Stopped;
                return Task.CompletedTask;
            }

            if (mp.IsPlaying || State == PlayerState.Opening || State == PlayerState.Buffering || State == PlayerState.Paused)
            {
                var sw = Stopwatch.StartNew();
                mp.Stop();
                _logger.LogInformation("[Playback] MediaPlayer.Stop() completed off UI thread in {ElapsedMs}ms.", sw.ElapsedMilliseconds);
            }

            State = PlayerState.Stopped;
            return Task.CompletedTask;
        });
    }

    public void Seek(long positionMs)
    {
        var mp = ActiveMediaPlayer;
        if (_isDisposed || mp == null || _durationMs <= 0) return;

        // Clamp safely between [0, duration - 250ms] to avoid EOF hanging
        var maxSeekable = Math.Max(0, _durationMs - 250);
        var clampedTime = Math.Clamp(positionMs, 0, maxSeekable);

        _positionMs = clampedTime;
        _positionRatio = _durationMs > 0 ? (float)clampedTime / _durationMs : 0f;

        lock (_seekLock)
        {
            _pendingSeekTimeMs = clampedTime;
            if (!_isSeekWorkerRunning)
            {
                _isSeekWorkerRunning = true;
                _ = Task.Run(ProcessPendingSeeksAsync);
            }
        }
    }

    private async Task ProcessPendingSeeksAsync()
    {
        while (true)
        {
            long targetMs;
            var mp = ActiveMediaPlayer;
            lock (_seekLock)
            {
                if (_pendingSeekTimeMs < 0 || mp == null || _isDisposed)
                {
                    _isSeekWorkerRunning = false;
                    _pendingSeekTimeMs = -1;
                    return;
                }

                targetMs = _pendingSeekTimeMs;
                _pendingSeekTimeMs = -1;
            }

            try
            {
                mp = ActiveMediaPlayer;
                if (mp != null && !_isDisposed)
                {
                    mp.Time = targetMs;
                    _positionMs = targetMs;
                    if (_durationMs > 0)
                    {
                        _positionRatio = (float)targetMs / _durationMs;
                    }
                    PositionChanged?.Invoke(_positionMs, _positionRatio);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background LibVLC seek to {TargetMs}ms failed.", targetMs);
            }

            await Task.Delay(35).ConfigureAwait(false);
        }
    }

    public void SeekRelative(long deltaMs)
    {
        var mp = ActiveMediaPlayer;
        if (_isDisposed || mp == null || _durationMs <= 0) return;
        Seek(_positionMs + deltaMs);
    }

    public void SetVolume(int volume)
    {
        _volume = Math.Clamp(volume, 0, 200);
        if (_volume > 0)
        {
            _previousVolume = _volume;
        }

        var mp = ActiveMediaPlayer;
        if (mp != null)
        {
            mp.Volume = _volume;
            if (_isMuted && _volume > 0)
            {
                mp.Mute = false;
                _isMuted = false;
            }
        }
        VolumeChanged?.Invoke(_volume, _isMuted);
    }

    public void ToggleMute()
    {
        var mp = ActiveMediaPlayer;
        if (mp != null)
        {
            _isMuted = !_isMuted;
            mp.Mute = _isMuted;
            if (!_isMuted && _volume == 0)
            {
                SetVolume(_previousVolume > 0 ? _previousVolume : 100);
                return;
            }
        }
        else
        {
            _isMuted = !_isMuted;
        }
        VolumeChanged?.Invoke(_volume, _isMuted);
    }

    public void SetPlaybackRate(float rate)
    {
        ApplyPlaybackRateCore(ActiveMediaPlayer, rate);
    }

    private void ApplyPlaybackRateCore(MediaPlayer? mp, float rate)
    {
        rate = (float)Math.Round(Math.Clamp(rate, 0.1f, 2.0f), 1);
        _playbackRate = rate;
        mp?.SetRate(rate);
        PlaybackRateChanged?.Invoke(_playbackRate);
    }

    public bool SetAudioTrack(int trackId)
    {
        var mp = ActiveMediaPlayer;
        if (mp == null) return false;
        var result = mp.SetAudioTrack(trackId);
        RefreshTracks();
        return result;
    }

    public bool SetSubtitleTrack(int trackId)
    {
        var mp = ActiveMediaPlayer;
        if (mp == null) return false;
        var savedVol = _volume;
        var savedMute = _isMuted;
        var result = mp.SetSpu(trackId);
        RefreshTracks();

        // Ensure audio volume and mute state are never altered by SPU track changes
        if (mp.Mute != savedMute)
        {
            mp.Mute = savedMute;
        }
        if (mp.Volume != savedVol && savedVol > 0)
        {
            mp.Volume = savedVol;
        }
        _isMuted = savedMute;
        _volume = savedVol;
        return result;
    }

    public Task<bool> AddExternalAudioAsync(string audioFilePath)
    {
        if (string.IsNullOrWhiteSpace(audioFilePath) || !File.Exists(audioFilePath))
        {
            _logger.LogWarning("External audio file does not exist: {Path}", audioFilePath);
            return Task.FromResult(false);
        }

        var mp = ActiveMediaPlayer;
        if (mp == null) return Task.FromResult(false);

        try
        {
            _externalAudioPath = audioFilePath;
            var fileUri = new Uri(audioFilePath).AbsoluteUri;
            var success = mp.AddSlave(MediaSlaveType.Audio, fileUri, select: true);
            _logger.LogInformation("Attached external audio slave {Path}, success: {Result}", audioFilePath, success);

            RefreshTracks();
            return Task.FromResult(success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to attach external audio file {Path}", audioFilePath);
            return Task.FromResult(false);
        }
    }

    public async Task<bool> RemoveExternalAudioAsync()
    {
        if (string.IsNullOrEmpty(_externalAudioPath)) return true;

        _externalAudioPath = null;
        if (!string.IsNullOrEmpty(_currentFilePath) && File.Exists(_currentFilePath))
        {
            var pos = _positionMs;
            var wasPlaying = IsPlaying;
            var opened = await OpenMediaAsync(_currentFilePath, pos).ConfigureAwait(false);
            if (opened && !wasPlaying)
            {
                Pause();
            }
            return opened;
        }

        RefreshTracks();
        return true;
    }

    public void SetAudioDelay(long delayMs)
    {
        _audioDelayMs = Math.Clamp(delayMs, -10000, 10000);
        var mp = ActiveMediaPlayer;
        if (mp != null)
        {
            mp.SetAudioDelay(_audioDelayMs * 1000);
            _logger.LogInformation("Applied audio delay: {DelayMs} ms", _audioDelayMs);
        }
        AudioDelayChanged?.Invoke(_audioDelayMs);
    }

    public void AdjustAudioDelay(long deltaMs)
    {
        SetAudioDelay(AudioDelayMs + deltaMs);
    }

    public Task<bool> AddExternalSubtitleAsync(string subtitleFilePath)
    {
        if (string.IsNullOrWhiteSpace(subtitleFilePath) || !File.Exists(subtitleFilePath))
        {
            _logger.LogWarning("External subtitle file does not exist: {Path}", subtitleFilePath);
            return Task.FromResult(false);
        }

        var mp = ActiveMediaPlayer;
        if (mp == null) return Task.FromResult(false);

        try
        {
            _externalSubtitlePath = subtitleFilePath;
            var fileUri = new Uri(subtitleFilePath).AbsoluteUri;
            var success = mp.AddSlave(MediaSlaveType.Subtitle, fileUri, select: true);
            _logger.LogInformation("Attached external subtitle slave {Path}, success: {Result}", subtitleFilePath, success);

            RefreshTracks();
            return Task.FromResult(success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to attach external subtitle file {Path}", subtitleFilePath);
            return Task.FromResult(false);
        }
    }

    public Task<bool> RemoveExternalSubtitleAsync()
    {
        _externalSubtitlePath = null;
        SetSubtitleTrack(-1);
        RefreshTracks();
        return Task.FromResult(true);
    }

    public async Task ApplySubtitleSettingsAsync(SubtitleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _subtitleSettings = settings.Clone();

        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(settings).ConfigureAwait(false);
        }

        // Reconfigure LibVLC with updated freetype parameters cleanly off the UI thread
        if (!string.IsNullOrEmpty(_currentFilePath))
        {
            var currentFile = _currentFilePath;
            var pos = _positionMs;
            var wasPlaying = IsPlaying;
            var audioTrack = CurrentAudioTrackId;
            var subTrack = CurrentSubtitleTrackId;
            var extAudio = _externalAudioPath;
            var extSub = _externalSubtitlePath;
            var targetVolume = _volume;
            var targetMuted = _isMuted;

            _coordinator.CancelPendingOpen();
            await _coordinator.ExecuteSerializedAsync(async (_, ct) =>
            {
                if (!File.Exists(currentFile))
                {
                    return false;
                }

                _isApplyingSubtitleSettings = true;
                try
                {
                    lock (_mediaLock)
                    {
                        _currentMedia?.Dispose();
                        _currentMedia = null;
                    }

                    var initResult = await EnsureInitializedWithSwapChainAsync(ct, forceRecreate: true).ConfigureAwait(false);
                    var session = initResult.Engine;
                    var reopenSw = Stopwatch.StartNew();
                    var opened = OpenAndStartOnSession(session, currentFile, pos, reopenSw, isOnline: false, httpHeaders: null);

                    if (opened)
                    {
                        session.MediaPlayer.Volume = targetVolume;
                        session.MediaPlayer.Mute = targetMuted;
                        _volume = targetVolume;
                        _isMuted = targetMuted;

                        if (!string.IsNullOrEmpty(extAudio) && File.Exists(extAudio))
                        {
                            session.MediaPlayer.AddSlave(MediaSlaveType.Audio, new Uri(extAudio).AbsoluteUri, select: true);
                        }
                        if (!string.IsNullOrEmpty(extSub) && File.Exists(extSub))
                        {
                            session.MediaPlayer.AddSlave(MediaSlaveType.Subtitle, new Uri(extSub).AbsoluteUri, select: true);
                        }
                        if (audioTrack != -1)
                        {
                            session.MediaPlayer.SetAudioTrack(audioTrack);
                        }
                        if (subTrack != -1)
                        {
                            session.MediaPlayer.SetSpu(subTrack);
                        }
                        if (!wasPlaying)
                        {
                            PauseSessionCore(session);
                        }
                        RefreshTracks();
                    }

                    return opened;
                }
                finally
                {
                    _isApplyingSubtitleSettings = false;
                    _volume = targetVolume;
                    _isMuted = targetMuted;
                    VolumeChanged?.Invoke(_volume, _isMuted);
                }
            }).ConfigureAwait(false);
        }

        SubtitleSettingsChanged?.Invoke();
    }

    private void RefreshTracks()
    {
        var mp = ActiveMediaPlayer;
        if (_isDisposed || mp == null) return;

        try
        {
            IReadOnlyList<PlayerTrackInfo> audioSnapshot;
            IReadOnlyList<PlayerTrackInfo> subSnapshot;

            lock (_tracksLock)
            {
                var audioList = new List<PlayerTrackInfo>();
                var rawAudio = mp.AudioTrackDescription;
                if (rawAudio != null)
                {
                    var currentAudioId = mp.AudioTrack;
                    foreach (var t in rawAudio)
                    {
                        if (t.Id != -1)
                        {
                            var trackName = t.Name ?? $"Audio Track {t.Id}";
                            if (!string.IsNullOrEmpty(_externalAudioPath) && t.Id == currentAudioId)
                            {
                                trackName = $"{trackName} (External: {Path.GetFileName(_externalAudioPath)})";
                            }
                            audioList.Add(new PlayerTrackInfo(t.Id, trackName, "Unknown", t.Id == currentAudioId));
                        }
                    }
                }

                var subList = new List<PlayerTrackInfo>();
                var rawSubs = mp.SpuDescription;
                if (rawSubs != null)
                {
                    var currentSpuId = mp.Spu;
                    subList.Add(new PlayerTrackInfo(-1, "Off", "None", currentSpuId == -1));
                    foreach (var s in rawSubs)
                    {
                        if (s.Id != -1)
                        {
                            var subName = s.Name ?? $"Subtitle {s.Id}";
                            if (!string.IsNullOrEmpty(_externalSubtitlePath) && s.Id == currentSpuId)
                            {
                                subName = $"{subName} (External: {Path.GetFileName(_externalSubtitlePath)})";
                            }
                            subList.Add(new PlayerTrackInfo(s.Id, subName, "Unknown", s.Id == currentSpuId));
                        }
                    }
                }

                audioSnapshot = audioList;
                subSnapshot = subList;
                AudioTracks = audioSnapshot;
                SubtitleTracks = subSnapshot;
            }

            TracksChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to refresh tracks description.");
        }
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        if (!_onlineSession || State is PlayerState.Paused or PlayerState.Error or PlayerState.Stopped or PlayerState.Ended) return;
        var buffering = e.Cache < 100;
        _onlineMonitor.Buffering(buffering);
        if (buffering) State = PlayerState.Buffering;
        else if (State == PlayerState.Buffering)
            State = _onlineMonitor.Snapshot().TimeToPlaying.HasValue ? PlayerState.Playing : PlayerState.Opening;
    }

    private void OnPlaying(object? sender, EventArgs e)
    {
        if (_onlineSession) _onlineMonitor.Playing();
        if (Interlocked.Exchange(ref _firstPlayingLogged, 1) == 0)
        {
            var elapsedMs = _activeOpenStopwatch?.ElapsedMilliseconds ?? -1;
            _logger.LogInformation(
                "[Playback] First LibVLC Playing state reached ({ElapsedMs}ms since OpenMedia request) for '{File}'.",
                elapsedMs,
                _onlineSession ? "online stream" : Path.GetFileName(_currentFilePath ?? string.Empty));
        }

        State = PlayerState.Playing;
        RefreshTracks();
    }

    private void OnPaused(object? sender, EventArgs e)
    {
        State = PlayerState.Paused;
    }

    private void OnStopped(object? sender, EventArgs e)
    {
        State = PlayerState.Stopped;
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        State = PlayerState.Ended;
        MediaEnded?.Invoke();
    }

    private void OnEncounteredError(object? sender, EventArgs e)
    {
        _logger.LogWarning("[Playback] LibVLC reported EncounteredError for '{File}'.", _onlineSession ? "online stream" : _currentFilePath);
        State = PlayerState.Error;
        PlaybackError?.Invoke(_onlineSession ? OnlineStreamException.Describe(OnlineStreamError.Playback) : "An error occurred during video decoding.");
    }

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        _positionMs = e.Time;
        if (_durationMs > 0)
        {
            _positionRatio = (float)_positionMs / _durationMs;
        }
        PositionChanged?.Invoke(_positionMs, _positionRatio);
    }

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        _durationMs = e.Length;
        DurationChanged?.Invoke(_durationMs);
        if (_durationMs > 0)
        {
            _positionRatio = (float)_positionMs / _durationMs;
        }
    }

    private void OnPositionChanged(object? sender, MediaPlayerPositionChangedEventArgs e)
    {
        _positionRatio = e.Position;
        if (_durationMs > 0 && _positionMs == 0)
        {
            _positionMs = (long)(e.Position * _durationMs);
            PositionChanged?.Invoke(_positionMs, _positionRatio);
        }
    }

    private void OnTracksUpdated(object? sender, EventArgs e)
    {
        RefreshTracks();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        lock (_seekLock)
        {
            _pendingSeekTimeMs = -1;
        }

        if (_attachedVideoView != null)
        {
            var vv = _attachedVideoView;
            _attachedVideoView = null;
            try
            {
                if (vv.DispatcherQueue != null && !vv.DispatcherQueue.HasThreadAccess)
                {
                    vv.DispatcherQueue.TryEnqueue(() =>
                    {
                        vv.Initialized -= OnVideoViewInitialized;
                        vv.Unloaded -= OnVideoViewUnloaded;
                    });
                }
                else
                {
                    vv.Initialized -= OnVideoViewInitialized;
                    vv.Unloaded -= OnVideoViewUnloaded;
                }
            }
            catch { }
        }

        try
        {
            var engine = _coordinator.CurrentEngine;
            if (engine != null)
            {
                UnhookMediaPlayerEvents(engine.MediaPlayer);
            }

            _coordinator.Dispose();

            lock (_mediaLock)
            {
                _currentMedia?.Dispose();
                _currentMedia = null;
            }

            _logger.LogInformation("VlcPlayerService disposed cleanly.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception during VlcPlayerService disposal.");
        }
    }
}
