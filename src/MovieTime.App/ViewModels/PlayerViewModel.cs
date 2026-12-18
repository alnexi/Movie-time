using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Entities;
using MovieTime.Core.Playback;
using MovieTime.Core.Services;
using MovieTime.Core.Streaming;
using MovieTime.Core.Theme;

namespace MovieTime.App.ViewModels;

/// <summary>
/// ViewModel managing the native player HUD, transport controls,
/// timeline scrubbing, track selection, and progress synchronization.
/// </summary>
public sealed class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly IVlcPlayerService _playerService;
    private readonly IMovieRepository _movieRepository;
    private readonly IMediaFileRepository _mediaFileRepository;
    private readonly IPlaybackProgressRepository _progressRepository;
    private readonly IEpisodeRepository? _episodeRepository;
    private readonly ISeriesRepository? _seriesRepository;
    private readonly ISeasonRepository? _seasonRepository;
    private readonly IFilePickerService? _filePickerService;
    private readonly ISubtitleSettingsService? _subtitleSettingsService;
    private readonly IThemeSettingsService? _themeSettingsService;
    private readonly ILogger<PlayerViewModel> _logger;
    private readonly IDispatcherService? _dispatcher;
    private readonly MovieTime.App.Services.PlaybackPowerManager? _powerManager;

    private int _movieId;
    private int _episodeId;
    private int _seriesId;
    private int _mediaFileId;
    private string _filePath = string.Empty;
    private string _movieTitle = string.Empty;
    private string _contextSubtitle = string.Empty;
    private string _currentTimeDisplay = "00:00";
    private string _remainingTimeDisplay = "-00:00";
    private string _durationDisplay = "00:00";
    private double _progressRatio;
    private long _positionMs;
    private long _durationMs;
    private MediaFile? _nextEpisodeMediaFile;
    private bool _episodePlaybackDurationKnown;
    private int _isStartingNextEpisode;
    private bool _isPlaying;
    private bool _isMuted;
    private int _volume = 100;
    private float _playbackRate = 1.0f;
    private bool _isSpeedHudVisible;
    private string _speedHudText = "1.0x Speed";
    private System.Threading.Timer? _speedHudTimer;

    // Shared minimal keyboard feedback (volume / seek / speed). One indicator per playback window.
    private bool _isHudFeedbackVisible;
    private string _hudFeedbackGlyph = string.Empty;
    private string _hudFeedbackText = string.Empty;
    private HudFeedbackKind _hudFeedbackKind = HudFeedbackKind.Volume;
    private System.Threading.Timer? _hudFeedbackTimer;
    private long _hudFeedbackGeneration;
    public static readonly TimeSpan HudFeedbackTimeout = TimeSpan.FromMilliseconds(750);
    public static readonly TimeSpan HudInactivityTimeout = TimeSpan.FromMilliseconds(1000);
    public static readonly TimeSpan HudPausedInactivityTimeout = TimeSpan.FromMilliseconds(10000);
    private readonly IHudInactivityTimer _hudInactivityTimer;
    private readonly object _hudTimerLock = new();
    private long _hudActivityGeneration;
    private bool _isInteractingWithControls;
    private bool _disposed;
    private bool _isControlsVisible = true;
    private bool _isAudioMenuOpen;
    private bool _isSubtitleMenuOpen;
    private bool _isInfoOpen;
    private bool _isFullscreen;
    private bool _isMiniPlayerActive;
    private int? _videoWidth;
    private int? _videoHeight;
    private PlayerHudAppearance _hudAppearance = PlayerHudAppearance.Tinted;
    private PlayerHudStyle _hudStyle = PlayerHudStyleHelper.Default;
    private int _hudSizePercent = PlayerHudSizeHelper.Default;
    private readonly bool _canOverrideHudAppearance;
    private PlayerHudAppearance? _hudAppearanceOverride;
    private bool _hasError;
    private bool _isOnlinePlayback;
    private string? _errorMessage;
    private bool _isDraggingSlider;
    private bool _isUpdatingFromPlayer;
    private string? _externalAudioPath;
    private string? _externalSubtitlePath;
    private long _audioDelayMs;
    private SubtitleSettings _subtitleSettings = new();
    private bool _isSubtitleAppearanceOpen;
    private bool _isKeyboardShortcutsOpen;

    public bool IsDraggingSlider => _isDraggingSlider;
    public bool IsInteractingWithControls => _isInteractingWithControls;
    public bool IsUpdatingFromPlayer => _isUpdatingFromPlayer;

    // Info card metadata
    private string? _resolutionDisplay;
    private string? _videoCodecDisplay;
    private string? _audioCodecDisplay;
    private string? _formatDisplay;
    private string? _fileSizeDisplay;

    private DateTime _lastSavedProgressTime = DateTime.MinValue;
    private readonly SemaphoreSlim _saveProgressLock = new(1, 1);
    private readonly object _playbackSessionLock = new();
    private long _playbackSessionId;
    private System.Threading.CancellationTokenSource? _playbackSessionCts;

    public event Action<string>? NavigationRequested;
    public event Action<bool>? FullscreenToggled;
    public event Action<ExternalPlaybackBookmark>? ExternalPlaybackBookmarkCreated;
    public event Action<string, bool>? ExternalPlaybackFinished;

    /// <summary>
    /// Raised when this window's video should move into or out of its Floating Mini Player.
    /// The playback session is never touched: the owning window re-parents its existing presentation,
    /// so position, audio, tracks, speed and volume all continue uninterrupted.
    /// </summary>
    public event Action<bool>? MiniPlayerRequested;

    public int MovieId => _movieId;
    public int EpisodeId => _episodeId;
    public int MediaFileId => _mediaFileId;
    public bool IsOnlinePlayback => _isOnlinePlayback;
    private string _onlineProvider = string.Empty;
    private string _onlineQuality = string.Empty;
    public string OnlinePlaybackDetails
    {
        get
        {
            if (!IsOnlinePlayback) return string.Empty;
            var metrics = _playerService.OnlineMeasurements;
            var start = metrics?.TimeToPlaying is TimeSpan time ? $"{time.TotalMilliseconds:F0} ms" : "Unavailable";
            var rebuffer = metrics?.RebufferCount.ToString() ?? "Unavailable";
            return $"{_onlineProvider} · LibVLC · {_onlineQuality}\n{_playerService.State}\nTime to Playing: {start} · Rebuffer events: {rebuffer}\nThroughput, buffer duration and dropped frames: unavailable";
        }
    }
    public string FilePath => _filePath;

    public string MovieTitle
    {
        get => _movieTitle;
        set => SetProperty(ref _movieTitle, value);
    }

    public string ContextSubtitle
    {
        get => _contextSubtitle;
        set => SetProperty(ref _contextSubtitle, value);
    }

    public string CurrentTimeDisplay
    {
        get => _currentTimeDisplay;
        set => SetProperty(ref _currentTimeDisplay, value);
    }

    public string RemainingTimeDisplay
    {
        get => _remainingTimeDisplay;
        set => SetProperty(ref _remainingTimeDisplay, value);
    }

    public string DurationDisplay
    {
        get => _durationDisplay;
        set => SetProperty(ref _durationDisplay, value);
    }

    public double ProgressRatio
    {
        get => _progressRatio;
        set
        {
            if (SetProperty(ref _progressRatio, value))
            {
                OnPropertyChanged(nameof(ProgressPercent));
            }
        }
    }

    public double ProgressPercent => ProgressRatio * 100.0;

    public long PositionMs
    {
        get => _positionMs;
        private set
        {
            if (SetProperty(ref _positionMs, value))
            {
                OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
            }
        }
    }

    public long DurationMs
    {
        get => _durationMs;
        private set
        {
            if (SetProperty(ref _durationMs, value))
            {
                OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
            }
        }
    }

    /// <summary>
    /// The Next Episode button appears during the final three minutes of an episode.
    /// </summary>
    private const long NextEpisodeWindowMs = 180_000;
    private PlayerState _episodePlayerState;

    public bool IsNextEpisodeButtonVisible =>
        (_episodePlayerState is PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering) &&
        _episodeId > 0 &&
        _seriesId > 0 &&
        _nextEpisodeMediaFile != null &&
        _episodePlaybackDurationKnown &&
        _durationMs > 0 &&
        Math.Max(0, _durationMs - _positionMs) <= NextEpisodeWindowMs;

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(IsPaused));
                OnPropertyChanged(nameof(PlayPauseGlyph));
                RestartHudInactivityForPlaybackState();
            }
        }
    }

    public bool IsPaused => !IsPlaying;
    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768"; // Pause vs Play

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(VolumeGlyph));
            }
        }
    }

    public int Volume
    {
        get => _volume;
        set
        {
            if (SetProperty(ref _volume, value))
            {
                OnPropertyChanged(nameof(VolumeGlyph));
                OnPropertyChanged(nameof(VolumePercentDisplay));
            }
        }
    }

    public string VolumePercentDisplay => $"{Volume}%";

    public float PlaybackRate
    {
        get => _playbackRate;
        set
        {
            if (SetProperty(ref _playbackRate, value))
            {
                OnPropertyChanged(nameof(PlaybackRateDisplay));
            }
        }
    }

    public string PlaybackRateDisplay => $"{PlaybackRate:0.0}x";

    public bool IsSpeedHudVisible
    {
        get => _isSpeedHudVisible;
        set => SetProperty(ref _isSpeedHudVisible, value);
    }

    public string SpeedHudText
    {
        get => _speedHudText;
        set => SetProperty(ref _speedHudText, value);
    }

    /// <summary>
    /// True while the compact volume, seek or speed indicator is on screen. It is independent of
    /// <see cref="IsControlsVisible"/>: keyboard adjustments never reveal the full HUD.
    /// </summary>
    public bool IsHudFeedbackVisible
    {
        get => _isHudFeedbackVisible;
        private set => SetProperty(ref _isHudFeedbackVisible, value);
    }

    /// <summary>Segoe Fluent Icons glyph describing the active feedback (volume level, seek direction or speed).</summary>
    public string HudFeedbackGlyph
    {
        get => _hudFeedbackGlyph;
        private set => SetProperty(ref _hudFeedbackGlyph, value);
    }

    /// <summary>Value shown in the feedback indicator, for example "105%", "+10s" or "1.5x".</summary>
    public string HudFeedbackText
    {
        get => _hudFeedbackText;
        private set => SetProperty(ref _hudFeedbackText, value);
    }

    /// <summary>
    /// Which feedback is currently shown. Kept on the view model so each playback window reports
    /// its own adjustment independently.
    /// </summary>
    public HudFeedbackKind HudFeedbackKind
    {
        get => _hudFeedbackKind;
        private set => SetProperty(ref _hudFeedbackKind, value);
    }

    public ICommand NavigateHomeCommand { get; }

    public string VolumeGlyph => IsMuted || Volume == 0 ? "\uE74F" : Volume < 50 ? "\uE993" : "\uE995";

    public bool IsControlsVisible
    {
        get => _isControlsVisible;
        set
        {
            if (SetProperty(ref _isControlsVisible, value))
            {
                OnPropertyChanged(nameof(IsClassicHudVisible));
                OnPropertyChanged(nameof(IsMinimalHudVisible));

                if (value)
                {
                    // The full HUD now carries the same information, so keep only one indicator on screen.
                    HideHudFeedback(immediate: true);
                }
            }
        }
    }

    /// <summary>
    /// True when the Classic HUD should be on screen: HUD visible and the Classic style selected.
    /// </summary>
    public bool IsClassicHudVisible => _isControlsVisible && _hudStyle == PlayerHudStyle.Classic;

    /// <summary>
    /// True when the Minimal HUD should be on screen: HUD visible and the Minimal style selected.
    /// </summary>
    public bool IsMinimalHudVisible => _isControlsVisible && _hudStyle == PlayerHudStyle.Minimal;

    public bool IsAudioMenuOpen
    {
        get => _isAudioMenuOpen;
        set
        {
            if (SetProperty(ref _isAudioMenuOpen, value))
            {
                if (value)
                {
                    IsSubtitleMenuOpen = false;
                    IsInfoOpen = false;
                }

                TriggerInteraction();
            }
        }
    }

    public bool IsSubtitleMenuOpen
    {
        get => _isSubtitleMenuOpen;
        set
        {
            if (SetProperty(ref _isSubtitleMenuOpen, value))
            {
                if (value)
                {
                    IsAudioMenuOpen = false;
                    IsInfoOpen = false;
                }

                TriggerInteraction();
            }
        }
    }

    public bool IsInfoOpen
    {
        get => _isInfoOpen;
        set
        {
            if (SetProperty(ref _isInfoOpen, value))
            {
                if (value)
                {
                    IsAudioMenuOpen = false;
                    IsSubtitleMenuOpen = false;
                }

                TriggerInteraction();
            }
        }
    }

    public bool IsFullscreen
    {
        get => _isFullscreen;
        set => SetProperty(ref _isFullscreen, value);
    }

    /// <summary>
    /// True while this window's video is presented in its Floating Mini Player. It is presentation
    /// state only: no playback call, media open or engine change happens when it flips, and each
    /// playback window owns its own value.
    /// </summary>
    public bool IsMiniPlayerActive
    {
        get => _isMiniPlayerActive;
        private set
        {
            if (SetProperty(ref _isMiniPlayerActive, value))
            {
                OnPropertyChanged(nameof(IsMiniPlayerAvailable));
                OnPropertyChanged(nameof(MiniPlayerActionGlyph));
            }
        }
    }

    /// <summary>
    /// True when the mini player can be entered: the window has media loaded and is not showing an error.
    /// </summary>
    public bool IsMiniPlayerAvailable => !HasError && !string.IsNullOrWhiteSpace(_filePath);

    /// <summary>The transport-bar icon for the mini player action: shrink, or restore when already floating.</summary>
    public string MiniPlayerActionGlyph => IsMiniPlayerActive ? "\uE740" : "\uE93C";

    /// <summary>
    /// The playing video's aspect ratio, used to size and resize the mini player so the picture is never
    /// stretched. Falls back to 16:9 until the media's dimensions are known.
    /// </summary>
    public double AspectRatioForMiniPlayer =>
        MiniPlayerLayout.GetAspectRatio(_videoWidth, _videoHeight);

    /// <summary>
    /// Enter or leave the Floating Mini Player for this window. Called by the owning window's action and
    /// by the Shift+M shortcut; it carries no playback state, so it is safe to invoke repeatedly.
    /// </summary>
    public void ToggleMiniPlayer()
    {
        if (IsMiniPlayerActive)
        {
            ExitMiniPlayer();
            return;
        }

        EnterMiniPlayer();
    }

    /// <summary>
    /// Asks the owning window to move this session's presentation into its floating mini player. The window
    /// reports the outcome back through <see cref="ApplyMiniPlayerState"/>, so the view model never claims a
    /// presentation the window did not apply. Returns false when there is nothing to present.
    /// </summary>
    public bool EnterMiniPlayer()
    {
        if (_disposed || IsMiniPlayerActive || !IsMiniPlayerAvailable)
        {
            return false;
        }

        MiniPlayerRequested?.Invoke(true);
        return true;
    }

    /// <summary>
    /// Asks the owning window to return this session's presentation to the normal player.
    /// Returns false when the mini player is not active.
    /// </summary>
    public bool ExitMiniPlayer()
    {
        if (_disposed || !IsMiniPlayerActive)
        {
            return false;
        }

        MiniPlayerRequested?.Invoke(false);
        return true;
    }

    /// <summary>
    /// Records the presentation the owning window actually applied. Called by the window after it has
    /// successfully entered or left the mini player, so state and screen never disagree.
    /// </summary>
    /// <remarks>
    /// This only records the state: the owning window owns the HUD countdown and reveals its controls after
    /// the switch, so no timer is started here.
    /// </remarks>
    public void ApplyMiniPlayerState(bool isActive)
    {
        if (_disposed || _isMiniPlayerActive == isActive)
        {
            return;
        }

        IsMiniPlayerActive = isActive;
    }

    public PlayerHudAppearance HudAppearance
    {
        get => _hudAppearance;
        private set
        {
            var sanitized = PlayerHudAppearanceHelper.Sanitize(value);
            if (SetProperty(ref _hudAppearance, sanitized))
            {
                OnPropertyChanged(nameof(IsTransparentHud));
                OnPropertyChanged(nameof(IsTintedHud));
            }
        }
    }

    public bool CanOverrideHudAppearance => _canOverrideHudAppearance;
    public bool IsHudAppearanceOverridden => _hudAppearanceOverride.HasValue;

    public void SetHudAppearanceOverride(PlayerHudAppearance? appearance)
    {
        if (!_canOverrideHudAppearance)
        {
            return;
        }

        var nextOverride = appearance.HasValue
            ? PlayerHudAppearanceHelper.Sanitize(appearance.Value)
            : (PlayerHudAppearance?)null;
        if (_hudAppearanceOverride == nextOverride)
        {
            return;
        }

        _hudAppearanceOverride = nextOverride;
        OnPropertyChanged(nameof(IsHudAppearanceOverridden));
        var globalAppearance = _themeSettingsService?.CurrentSettings.PlayerHudAppearance
            ?? PlayerHudAppearanceHelper.Default;
        HudAppearance = nextOverride ?? globalAppearance;
    }

    public bool IsTransparentHud => _hudAppearance == PlayerHudAppearance.Transparent;
    public bool IsTintedHud => _hudAppearance == PlayerHudAppearance.Tinted;

    /// <summary>
    /// Layout style for this window's HUD. Independent from <see cref="HudAppearance"/>, and shared by every
    /// playback window through the global theme settings.
    /// </summary>
    public PlayerHudStyle HudStyle
    {
        get => _hudStyle;
        private set
        {
            var sanitized = PlayerHudStyleHelper.Sanitize(value);
            if (SetProperty(ref _hudStyle, sanitized))
            {
                OnPropertyChanged(nameof(IsClassicHudStyle));
                OnPropertyChanged(nameof(IsMinimalHudStyle));
                OnPropertyChanged(nameof(IsClassicHudVisible));
                OnPropertyChanged(nameof(IsMinimalHudVisible));
            }
        }
    }

    public bool IsClassicHudStyle => _hudStyle == PlayerHudStyle.Classic;
    public bool IsMinimalHudStyle => _hudStyle == PlayerHudStyle.Minimal;

    /// <summary>
    /// Global size percentage for the player HUD (Classic and Minimal).
    /// </summary>
    public int HudSizePercent
    {
        get => _hudSizePercent;
        private set
        {
            var sanitized = PlayerHudSizeHelper.Sanitize(value);
            if (SetProperty(ref _hudSizePercent, sanitized))
            {
                OnPropertyChanged(nameof(HudScale));
            }
        }
    }

    public double HudScale => _hudSizePercent / 100.0;

    public bool HasError
    {
        get => _hasError;
        set
        {
            if (SetProperty(ref _hasError, value))
            {
                OnPropertyChanged(nameof(IsMiniPlayerAvailable));
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public string? ResolutionDisplay
    {
        get => _resolutionDisplay;
        set => SetProperty(ref _resolutionDisplay, value);
    }

    public string? VideoCodecDisplay
    {
        get => _videoCodecDisplay;
        set => SetProperty(ref _videoCodecDisplay, value);
    }

    public string? AudioCodecDisplay
    {
        get => _audioCodecDisplay;
        set => SetProperty(ref _audioCodecDisplay, value);
    }

    public string? FormatDisplay
    {
        get => _formatDisplay;
        set => SetProperty(ref _formatDisplay, value);
    }

    public string? FileSizeDisplay
    {
        get => _fileSizeDisplay;
        set => SetProperty(ref _fileSizeDisplay, value);
    }

    public ObservableCollection<PlayerTrackInfo> AudioTracks { get; } = new();
    public ObservableCollection<PlayerTrackInfo> SubtitleTracks { get; } = new();

    public string? ExternalAudioPath
    {
        get => _externalAudioPath;
        private set
        {
            if (SetProperty(ref _externalAudioPath, value))
            {
                OnPropertyChanged(nameof(ExternalAudioFileName));
                OnPropertyChanged(nameof(HasExternalAudio));
            }
        }
    }

    public string ExternalAudioFileName => !string.IsNullOrEmpty(_externalAudioPath) ? Path.GetFileName(_externalAudioPath) : "None";
    public bool HasExternalAudio => !string.IsNullOrEmpty(_externalAudioPath);

    public string? ExternalSubtitlePath
    {
        get => _externalSubtitlePath;
        private set
        {
            if (SetProperty(ref _externalSubtitlePath, value))
            {
                OnPropertyChanged(nameof(ExternalSubtitleFileName));
                OnPropertyChanged(nameof(HasExternalSubtitle));
            }
        }
    }

    public string ExternalSubtitleFileName => !string.IsNullOrEmpty(_externalSubtitlePath) ? Path.GetFileName(_externalSubtitlePath) : "None";
    public bool HasExternalSubtitle => !string.IsNullOrEmpty(_externalSubtitlePath);

    public long AudioDelayMs
    {
        get => _audioDelayMs;
        private set
        {
            if (SetProperty(ref _audioDelayMs, value))
            {
                OnPropertyChanged(nameof(AudioDelayDisplay));
            }
        }
    }

    public string AudioDelayDisplay => _audioDelayMs == 0 ? "0 ms" : _audioDelayMs > 0 ? $"+{_audioDelayMs} ms" : $"{_audioDelayMs} ms";

    public SubtitleSettings SubtitleSettings => _subtitleSettings;
    public SubtitleFontSize SubtitleFontSize => _subtitleSettings.FontSize;
    public SubtitleColor SubtitleColor => _subtitleSettings.Color;
    public SubtitleOutline SubtitleOutline => _subtitleSettings.Outline;
    public SubtitleBackground SubtitleBackground => _subtitleSettings.Background;
    public SubtitlePosition SubtitlePosition => _subtitleSettings.Position;

    public bool IsSubtitleAppearanceOpen
    {
        get => _isSubtitleAppearanceOpen;
        set => SetProperty(ref _isSubtitleAppearanceOpen, value);
    }

    public bool IsKeyboardShortcutsOpen
    {
        get => _isKeyboardShortcutsOpen;
        set => SetProperty(ref _isKeyboardShortcutsOpen, value);
    }

    public ICommand PlayPauseCommand { get; }
    public ICommand SeekForwardCommand { get; }
    public ICommand SeekBackwardCommand { get; }
    public ICommand SeekForward5sCommand { get; }
    public ICommand SeekBackward5sCommand { get; }
    public ICommand SeekToPercentageCommand { get; }
    public ICommand ToggleMuteCommand { get; }
    public ICommand ToggleFullscreenCommand { get; }
    public ICommand ToggleAudioMenuCommand { get; }
    public ICommand ToggleMiniPlayerCommand { get; }
    public ICommand ToggleSubtitleMenuCommand { get; }
    public ICommand ToggleInfoCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand SelectAudioTrackCommand { get; }
    public ICommand SelectSubtitleTrackCommand { get; }
    public ICommand AdjustAudioDelayCommand { get; }
    public ICommand ResetAudioDelayCommand { get; }
    public ICommand LoadExternalAudioCommand { get; }
    public ICommand RemoveExternalAudioCommand { get; }
    public ICommand LoadExternalSubtitleCommand { get; }
    public ICommand RemoveExternalSubtitleCommand { get; }
    public ICommand ToggleSubtitleAppearanceCommand { get; }
    public ICommand ToggleKeyboardShortcutsCommand { get; }
    public ICommand SetSubtitleFontSizeCommand { get; }
    public ICommand SetSubtitleColorCommand { get; }
    public ICommand SetSubtitleOutlineCommand { get; }
    public ICommand SetSubtitleBackgroundCommand { get; }
    public ICommand SetSubtitlePositionCommand { get; }
    public ICommand ResetSubtitleSettingsCommand { get; }
    public ICommand IncreaseSpeedCommand { get; }
    public ICommand DecreaseSpeedCommand { get; }
    public ICommand SetPlaybackRateCommand { get; }
    public ICommand IncreaseVolumeCommand { get; }
    public ICommand DecreaseVolumeCommand { get; }
    public ICommand SetVolumeCommand { get; }
    public ICommand PlayNextInPlaylistCommand { get; }
    public ICommand PlayPreviousInPlaylistCommand { get; }
    public ICommand PlayNextEpisodeCommand { get; }

    public PlayerViewModel(
        IVlcPlayerService playerService,
        IMovieRepository movieRepository,
        IMediaFileRepository mediaFileRepository,
        IPlaybackProgressRepository progressRepository,
        ILogger<PlayerViewModel>? logger = null,
        IDispatcherService? dispatcher = null,
        IFilePickerService? filePickerService = null,
        IEpisodeRepository? episodeRepository = null,
        ISeriesRepository? seriesRepository = null,
        ISeasonRepository? seasonRepository = null,
        ISubtitleSettingsService? subtitleSettingsService = null,
        IHudInactivityTimer? hudInactivityTimer = null,
        IThemeSettingsService? themeSettingsService = null,
        bool canOverrideHudAppearance = false,
        MovieTime.App.Services.PlaybackPowerManager? powerManager = null)
    {
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _powerManager = powerManager;
        _movieRepository = movieRepository ?? throw new ArgumentNullException(nameof(movieRepository));
        _mediaFileRepository = mediaFileRepository ?? throw new ArgumentNullException(nameof(mediaFileRepository));
        _progressRepository = progressRepository ?? throw new ArgumentNullException(nameof(progressRepository));
        _episodeRepository = episodeRepository;
        _seriesRepository = seriesRepository;
        _seasonRepository = seasonRepository;
        _logger = logger ?? NullLogger<PlayerViewModel>.Instance;
        _dispatcher = dispatcher;
        _filePickerService = filePickerService;
        _subtitleSettingsService = subtitleSettingsService;
        _themeSettingsService = themeSettingsService;
        _canOverrideHudAppearance = canOverrideHudAppearance;
        _hudAppearance = PlayerHudAppearanceHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudAppearance ?? PlayerHudAppearanceHelper.Default);
        _hudStyle = PlayerHudStyleHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudStyle ?? PlayerHudStyleHelper.Default);
        _hudSizePercent = PlayerHudSizeHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudSizePercent ?? PlayerHudSizeHelper.Default);
        if (_themeSettingsService != null)
        {
            _themeSettingsService.SettingsChanged += OnThemeSettingsChanged;
        }
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _playerService.CurrentSubtitleSettings ?? new SubtitleSettings();
        _hudInactivityTimer = hudInactivityTimer ?? new SingleShotHudInactivityTimer();
        _hudInactivityTimer.Interval = HudInactivityTimeout;
        _hudInactivityTimer.Elapsed += OnHudInactivityTimerElapsed;

        PlayPauseCommand = new RelayCommand(OnPlayPause);
        SeekForwardCommand = new RelayCommand(() => SeekRelative(10000));
        SeekBackwardCommand = new RelayCommand(() => SeekRelative(-10000));
        SeekForward5sCommand = new RelayCommand(() => SeekRelative(5000));
        SeekBackward5sCommand = new RelayCommand(() => SeekRelative(-5000));
        SeekToPercentageCommand = new RelayCommand<int>(SeekToPercentage);
        ToggleMuteCommand = new RelayCommand(OnToggleMute);
        ToggleFullscreenCommand = new RelayCommand(OnToggleFullscreen);
        ToggleAudioMenuCommand = new RelayCommand(() => IsAudioMenuOpen = !IsAudioMenuOpen);
        ToggleMiniPlayerCommand = new RelayCommand(ToggleMiniPlayer);
        ToggleSubtitleMenuCommand = new RelayCommand(() => IsSubtitleMenuOpen = !IsSubtitleMenuOpen);
        ToggleInfoCommand = new RelayCommand(() => IsInfoOpen = !IsInfoOpen);
        BackCommand = new RelayCommand(OnBack);
        SelectAudioTrackCommand = new RelayCommand<PlayerTrackInfo>(SelectAudioTrack);
        SelectSubtitleTrackCommand = new RelayCommand<PlayerTrackInfo>(SelectSubtitleTrack);

        AdjustAudioDelayCommand = new RelayCommand<long>(delta => AdjustAudioDelay(delta));
        ResetAudioDelayCommand = new RelayCommand(() => SetAudioDelay(0));
        LoadExternalAudioCommand = new RelayCommand(async () => await LoadExternalAudioAsync());
        RemoveExternalAudioCommand = new RelayCommand(async () => await RemoveExternalAudioAsync());
        LoadExternalSubtitleCommand = new RelayCommand(async () => await LoadExternalSubtitleAsync());
        RemoveExternalSubtitleCommand = new RelayCommand(async () => await RemoveExternalSubtitleAsync());
        ToggleSubtitleAppearanceCommand = new RelayCommand(() => IsSubtitleAppearanceOpen = !IsSubtitleAppearanceOpen);
        ToggleKeyboardShortcutsCommand = new RelayCommand(() => IsKeyboardShortcutsOpen = !IsKeyboardShortcutsOpen);

        SetSubtitleFontSizeCommand = new RelayCommand<SubtitleFontSize>(async s => await SetSubtitleFontSizeAsync(s));
        SetSubtitleColorCommand = new RelayCommand<SubtitleColor>(async c => await SetSubtitleColorAsync(c));
        SetSubtitleOutlineCommand = new RelayCommand<SubtitleOutline>(async o => await SetSubtitleOutlineAsync(o));
        SetSubtitleBackgroundCommand = new RelayCommand<SubtitleBackground>(async b => await SetSubtitleBackgroundAsync(b));
        SetSubtitlePositionCommand = new RelayCommand<SubtitlePosition>(async p => await SetSubtitlePositionAsync(p));
        ResetSubtitleSettingsCommand = new RelayCommand(async () => await ResetSubtitleSettingsAsync());
        IncreaseSpeedCommand = new RelayCommand(IncreaseSpeed);
        DecreaseSpeedCommand = new RelayCommand(DecreaseSpeed);
        SetPlaybackRateCommand = new RelayCommand<float>(SetPlaybackRate);
        IncreaseVolumeCommand = new RelayCommand(() => IncreaseVolume(5));
        DecreaseVolumeCommand = new RelayCommand(() => DecreaseVolume(5));
        SetVolumeCommand = new RelayCommand<int>(SetVolume);
        PlayNextInPlaylistCommand = new RelayCommand(async () => await PlayNextInPlaylistAsync());
        PlayPreviousInPlaylistCommand = new RelayCommand(async () => await PlayPreviousInPlaylistAsync());
        PlayNextEpisodeCommand = new RelayCommand(async () => await PlayNextEpisodeAsync());
        NavigateHomeCommand = new AsyncRelayCommand(async () =>
        {
            await StopPlaybackAsync().ConfigureAwait(false);
            RunOnUi(() => NavigationRequested?.Invoke("Home"));
        });

        HookPlayerEvents();
    }

    private void HookPlayerEvents()
    {
        _playerService.StateChanged += OnPlayerStateChanged;
        _playerService.PositionChanged += OnPlayerPositionChanged;
        _playerService.DurationChanged += OnPlayerDurationChanged;
        _playerService.TracksChanged += OnPlayerTracksChanged;
        _playerService.PlaybackError += OnPlayerPlaybackError;
        _playerService.MediaEnded += OnPlayerMediaEnded;
        _playerService.AudioDelayChanged += OnPlayerAudioDelayChanged;
        _playerService.SubtitleSettingsChanged += OnPlayerSubtitleSettingsChanged;
        _playerService.PlaybackRateChanged += OnPlayerPlaybackRateChanged;
        _playerService.VolumeChanged += OnPlayerVolumeChanged;
    }

    private void UnhookPlayerEvents()
    {
        _playerService.StateChanged -= OnPlayerStateChanged;
        _playerService.PositionChanged -= OnPlayerPositionChanged;
        _playerService.DurationChanged -= OnPlayerDurationChanged;
        _playerService.TracksChanged -= OnPlayerTracksChanged;
        _playerService.PlaybackError -= OnPlayerPlaybackError;
        _playerService.MediaEnded -= OnPlayerMediaEnded;
        _playerService.AudioDelayChanged -= OnPlayerAudioDelayChanged;
        _playerService.SubtitleSettingsChanged -= OnPlayerSubtitleSettingsChanged;
        _playerService.PlaybackRateChanged -= OnPlayerPlaybackRateChanged;
        _playerService.VolumeChanged -= OnPlayerVolumeChanged;
    }

    private (long SessionId, System.Threading.CancellationTokenSource Cts) BeginPlaybackSession()
    {
        System.Threading.CancellationTokenSource? previous;
        var next = new System.Threading.CancellationTokenSource();
        long sessionId;

        lock (_playbackSessionLock)
        {
            sessionId = ++_playbackSessionId;
            previous = _playbackSessionCts;
            _playbackSessionCts = next;
        }

        try { previous?.Cancel(); } catch { }
        return (sessionId, next);
    }

    private void ReleasePlaybackSessionCts(long sessionId, System.Threading.CancellationTokenSource cts)
    {
        lock (_playbackSessionLock)
        {
            if (_playbackSessionId == sessionId && ReferenceEquals(_playbackSessionCts, cts))
            {
                _playbackSessionCts = null;
            }
        }

        try { cts.Dispose(); } catch { }
    }

    private void CancelPlaybackSession()
    {
        System.Threading.CancellationTokenSource? current;
        lock (_playbackSessionLock)
        {
            _playbackSessionId++;
            current = _playbackSessionCts;
            _playbackSessionCts = null;
        }

        try { current?.Cancel(); } catch { }
    }

    private bool IsCurrentPlaybackSession(long sessionId)
    {
        lock (_playbackSessionLock)
        {
            return !_disposed && _playbackSessionId == sessionId;
        }
    }

    public async Task InitializeAsync(string filePath, int? movieId = null, int? episodeId = null, long startPositionMs = 0)
    {
        var (sessionId, sessionCts) = BeginPlaybackSession();
        var sessionCt = sessionCts.Token;
        var targetPath = filePath ?? string.Empty;
        _filePath = targetPath;
        _isOnlinePlayback = false;
        OnPropertyChanged(nameof(IsOnlinePlayback));
        OnPropertyChanged(nameof(IsMiniPlayerAvailable));
        _movieId = movieId ?? 0;
        _episodeId = episodeId ?? 0;
        _seriesId = 0;
        _nextEpisodeMediaFile = null;
        _episodePlaybackDurationKnown = false;
        _episodePlayerState = PlayerState.Opening;
        OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));

        // Restore global persistent subtitle and HUD appearance preferences
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _playerService.CurrentSubtitleSettings ?? _subtitleSettings;
        var initialHudAppearance = PlayerHudAppearanceHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudAppearance ?? PlayerHudAppearanceHelper.Default);
        var initialHudStyle = PlayerHudStyleHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudStyle ?? PlayerHudStyleHelper.Default);
        var initialHudSizePercent = PlayerHudSizeHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudSizePercent ?? PlayerHudSizeHelper.Default);
        RunOnUi(() =>
        {
            HasError = false;
            ErrorMessage = null;
            IsControlsVisible = true;
            HudAppearance = _hudAppearanceOverride ?? initialHudAppearance;
            HudStyle = initialHudStyle;
            HudSizePercent = initialHudSizePercent;
            NotifySubtitleSettingsChanged();
        });

        try
        {
            if (_themeSettingsService != null)
            {
                var loadedThemeSettings = await _themeSettingsService.LoadSettingsAsync().ConfigureAwait(false);
                if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
                {
                    return;
                }

                var restoredHudAppearance = PlayerHudAppearanceHelper.Sanitize(loadedThemeSettings.PlayerHudAppearance);
                var restoredHudSizePercent = PlayerHudSizeHelper.Sanitize(loadedThemeSettings.PlayerHudSizePercent);
                RunOnUi(() =>
                {
                    if (!_disposed && IsCurrentPlaybackSession(sessionId))
                    {
                        HudAppearance = _hudAppearanceOverride ?? restoredHudAppearance;
                        HudSizePercent = restoredHudSizePercent;
                    }
                });
            }

            bool exists = !string.IsNullOrWhiteSpace(targetPath)
                && await Task.Run(() => File.Exists(targetPath), sessionCt).ConfigureAwait(false);

            if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
            {
                return;
            }

            if (!exists)
            {
                RunOnUi(() =>
                {
                    HasError = true;
                    ErrorMessage = $"Local media file could not be found:\n{targetPath}";
                    StopHudInactivityTimer();
                });
                _logger.LogWarning("Playback failed: file does not exist: {Path}", targetPath);
                return;
            }

            // 1. Resolve Movie, TV Episode, and MediaFile metadata from SQLite off UI synchronization context
            await ResolveMetadataAsync(sessionId, sessionCt).ConfigureAwait(false);
            if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
            {
                return;
            }

            // 2. Check for saved resume position in SQLite (or an explicit resume position for a non-library video)
            long resumePositionMs = 0;
            if (startPositionMs > 0)
            {
                resumePositionMs = startPositionMs;
            }
            else if (_mediaFileId > 0)
            {
                var saved = await _progressRepository.GetByMediaFileIdAsync(_mediaFileId).ConfigureAwait(false);
                if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
                {
                    return;
                }

                if (saved != null && !saved.IsFinished && saved.DurationTicks > 0)
                {
                    var savedMs = saved.PositionTicks / TimeSpan.TicksPerMillisecond;
                    var totalMs = saved.DurationTicks / TimeSpan.TicksPerMillisecond;

                    // Resume if watched > 10 seconds and more than 30 seconds before the end
                    if (savedMs > 10_000 && (totalMs <= 0 || savedMs < totalMs - 30_000))
                    {
                        resumePositionMs = savedMs;
                        _logger.LogInformation("Resuming media from saved progress: {Seconds}s", resumePositionMs / 1000);
                    }
                }
            }

            // 3. Open media with native LibVLC asynchronously off the UI thread
            var opened = await _playerService.OpenMediaAsync(targetPath, resumePositionMs).ConfigureAwait(false);
            if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
            {
                return;
            }

            if (!opened)
            {
                RunOnUi(() =>
                {
                    HasError = true;
                    ErrorMessage = "LibVLC was unable to open or decode this video file.";
                    StopHudInactivityTimer();
                });
            }
            else
            {
                TriggerInteraction();
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Playback initialization superseded or stopped before opening media for '{Path}'.", targetPath);
        }
        finally
        {
            ReleasePlaybackSessionCts(sessionId, sessionCts);
        }
    }

    public async Task InitializeOnlineAsync(OnlineMediaSource source, long startPositionMs = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (sessionId, sessionCts) = BeginPlaybackSession();
        var sessionCt = sessionCts.Token;
        _filePath = source.OriginalUri.AbsoluteUri;
        _isOnlinePlayback = true;
        _onlineProvider = source.Provider;
        _onlineQuality = source.Kind != OnlineMediaKind.Progressive ? "Auto quality" :
            source.SelectedHeight is int height ? $"{height}p selected" : "Source quality";
        _movieId = 0;
        _episodeId = 0;
        _seriesId = 0;
        _mediaFileId = 0;
        _nextEpisodeMediaFile = null;
        _episodePlaybackDurationKnown = false;
        _episodePlayerState = PlayerState.Opening;
        _playlistQueue.Clear();
        _playlistIndex = -1;
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(IsOnlinePlayback));
        OnPropertyChanged(nameof(IsMiniPlayerAvailable));
        OnPropertyChanged(nameof(MediaFileId));
        OnPropertyChanged(nameof(HasPlaylistQueue));
        OnPropertyChanged(nameof(HasNextInPlaylist));
        OnPropertyChanged(nameof(HasPreviousInPlaylist));
        OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));

        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _playerService.CurrentSubtitleSettings ?? _subtitleSettings;
        var initialHudAppearance = PlayerHudAppearanceHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudAppearance ?? PlayerHudAppearanceHelper.Default);
        var initialHudStyle = PlayerHudStyleHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudStyle ?? PlayerHudStyleHelper.Default);
        var initialHudSizePercent = PlayerHudSizeHelper.Sanitize(
            _themeSettingsService?.CurrentSettings.PlayerHudSizePercent ?? PlayerHudSizeHelper.Default);
        RunOnUi(() =>
        {
            HasError = false;
            ErrorMessage = null;
            IsControlsVisible = true;
            MovieTitle = string.IsNullOrWhiteSpace(source.Title) ? source.OriginalUri.Host : source.Title;
            ContextSubtitle = $"Online stream  ·  {source.OriginalUri.Host}";
            ResolutionDisplay = VideoCodecDisplay = AudioCodecDisplay = FileSizeDisplay = "Unavailable";
            FormatDisplay = source.Format?.ToUpperInvariant() ?? "Unavailable";
            OnPropertyChanged(nameof(OnlinePlaybackDetails));
            PositionMs = 0;
            DurationMs = 0;
            ProgressRatio = 0;
            CurrentTimeDisplay = "00:00";
            RemainingTimeDisplay = "-00:00";
            DurationDisplay = "00:00";
            AudioTracks.Clear();
            SubtitleTracks.Clear();
            OnPropertyChanged(nameof(HasNextInPlaylist));
            OnPropertyChanged(nameof(HasPreviousInPlaylist));
            HudAppearance = _hudAppearanceOverride ?? initialHudAppearance;
            HudStyle = initialHudStyle;
            HudSizePercent = initialHudSizePercent;
            NotifySubtitleSettingsChanged();
        });

        try
        {
            if (_themeSettingsService != null)
            {
                var loadedThemeSettings = await _themeSettingsService.LoadSettingsAsync().ConfigureAwait(false);
                if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
                {
                    return;
                }

                var restoredHudAppearance = PlayerHudAppearanceHelper.Sanitize(loadedThemeSettings.PlayerHudAppearance);
                var restoredHudSizePercent = PlayerHudSizeHelper.Sanitize(loadedThemeSettings.PlayerHudSizePercent);
                RunOnUi(() =>
                {
                    if (!_disposed && IsCurrentPlaybackSession(sessionId))
                    {
                        HudAppearance = _hudAppearanceOverride ?? restoredHudAppearance;
                        HudSizePercent = restoredHudSizePercent;
                    }
                });
            }

            if (!OnlineAddressPolicy.TryParse(source.PlaybackUrl, out _))
            {
                RunOnUi(() =>
                {
                    HasError = true;
                    ErrorMessage = "The resolved online media address is invalid.";
                    StopHudInactivityTimer();
                });
                return;
            }

            var opened = await _playerService.OpenOnlineMediaAsync(source, startPositionMs).ConfigureAwait(false);
            if (!IsCurrentPlaybackSession(sessionId) || sessionCt.IsCancellationRequested)
            {
                return;
            }

            if (!opened)
            {
                RunOnUi(() =>
                {
                    HasError = true;
                    ErrorMessage = "LibVLC was unable to open this online stream. The link may have expired or may not be supported.";
                    StopHudInactivityTimer();
                });
            }
            else
            {
                TriggerInteraction();
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Online playback initialization was superseded for '{Host}'.", source.OriginalUri.Host);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Online playback initialization failed for '{Host}'.", source.OriginalUri.Host);
            RunOnUi(() =>
            {
                HasError = true;
                ErrorMessage = ex.Message;
                StopHudInactivityTimer();
            });
        }
        finally
        {
            ReleasePlaybackSessionCts(sessionId, sessionCts);
        }
    }

    private async Task ResolveMetadataAsync(long sessionId, System.Threading.CancellationToken cancellationToken)
    {
        Movie? movie = null;
        Episode? episode = null;
        MediaFile? nextEpisodeMediaFile = null;

        if (_movieId > 0)
        {
            movie = await _movieRepository.GetByIdAsync(_movieId).ConfigureAwait(false);
        }

        if (_episodeId > 0 && _episodeRepository != null)
        {
            episode = await _episodeRepository.GetByIdAsync(_episodeId).ConfigureAwait(false);
        }

        MediaFile? mediaFile = null;
        if (!string.IsNullOrWhiteSpace(_filePath))
        {
            mediaFile = await _mediaFileRepository.GetByPathAsync(_filePath).ConfigureAwait(false);
            if (mediaFile != null)
            {
                _mediaFileId = mediaFile.Id;
                if (movie == null && mediaFile.MovieId.HasValue)
                {
                    _movieId = mediaFile.MovieId.Value;
                    movie = await _movieRepository.GetByIdAsync(_movieId).ConfigureAwait(false);
                }
                if (episode == null && mediaFile.EpisodeId.HasValue && _episodeRepository != null)
                {
                    _episodeId = mediaFile.EpisodeId.Value;
                    episode = await _episodeRepository.GetByIdAsync(_episodeId).ConfigureAwait(false);
                }
            }
        }

        if (!IsCurrentPlaybackSession(sessionId) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        string titleText;
        string subtitleText;

        if (episode != null)
        {
            _seriesId = episode.SeriesId;
            nextEpisodeMediaFile = await FindNextEpisodeMediaFileAsync(episode).ConfigureAwait(false);
            Season? season = _seasonRepository != null ? await _seasonRepository.GetByIdAsync(episode.SeasonId).ConfigureAwait(false) : null;
            Series? series = _seriesRepository != null ? await _seriesRepository.GetByIdAsync(episode.SeriesId).ConfigureAwait(false) : null;

            titleText = series?.Title ?? "TV Episode";
            var sNum = season?.SeasonNumber ?? 1;
            var parts = new System.Collections.Generic.List<string>
            {
                $"Season {sNum}, Episode {episode.EpisodeNumber} • {episode.Title}"
            };

            if (mediaFile != null)
            {
                if (mediaFile.VideoHeight >= 2160 || mediaFile.VideoWidth >= 3840) parts.Add("4K UHD");
                else if (mediaFile.VideoHeight >= 1080 || mediaFile.VideoWidth >= 1920) parts.Add("1080p HD");
                else if (mediaFile.VideoHeight >= 720 || mediaFile.VideoWidth >= 1280) parts.Add("720p HD");

                if (!string.IsNullOrWhiteSpace(mediaFile.VideoCodec)) parts.Add(mediaFile.VideoCodec.ToUpperInvariant());
            }

            subtitleText = string.Join(" • ", parts);
        }
        else if (movie != null)
        {
            titleText = movie.Title;
            var parts = new System.Collections.Generic.List<string>();
            if (movie.ReleaseYear.HasValue && movie.ReleaseYear.Value > 0) parts.Add(movie.ReleaseYear.Value.ToString());
            if (!string.IsNullOrWhiteSpace(movie.Edition)) parts.Add(movie.Edition);

            if (mediaFile != null)
            {
                if (mediaFile.VideoHeight >= 2160 || mediaFile.VideoWidth >= 3840) parts.Add("4K UHD");
                else if (mediaFile.VideoHeight >= 1080 || mediaFile.VideoWidth >= 1920) parts.Add("1080p HD");
                else if (mediaFile.VideoHeight >= 720 || mediaFile.VideoWidth >= 1280) parts.Add("720p HD");

                if (!string.IsNullOrWhiteSpace(mediaFile.VideoCodec)) parts.Add(mediaFile.VideoCodec.ToUpperInvariant());
            }

            subtitleText = string.Join(" • ", parts);
        }
        else
        {
            titleText = Path.GetFileNameWithoutExtension(_filePath);
            subtitleText = Path.GetExtension(_filePath).TrimStart('.').ToUpperInvariant();
        }

        RunOnUi(() =>
        {
            if (!IsCurrentPlaybackSession(sessionId))
            {
                return;
            }

            MovieTitle = titleText;
            ContextSubtitle = subtitleText;
            _nextEpisodeMediaFile = nextEpisodeMediaFile;
            OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));

            if (mediaFile != null)
            {
                ResolutionDisplay = mediaFile.VideoWidth.HasValue && mediaFile.VideoHeight.HasValue
                    ? $"{mediaFile.VideoWidth} x {mediaFile.VideoHeight}"
                    : "Unknown";
                _videoWidth = mediaFile.VideoWidth;
                _videoHeight = mediaFile.VideoHeight;
                OnPropertyChanged(nameof(AspectRatioForMiniPlayer));
                VideoCodecDisplay = mediaFile.VideoCodec ?? "Unknown";
                AudioCodecDisplay = mediaFile.AudioCodec ?? "Unknown";
                FormatDisplay = mediaFile.ContainerFormat?.ToUpperInvariant() ?? Path.GetExtension(_filePath).TrimStart('.').ToUpperInvariant();
                if (mediaFile.SizeBytes > 0)
                {
                    double gb = mediaFile.SizeBytes / (1024.0 * 1024.0 * 1024.0);
                    FileSizeDisplay = $"{gb:F1} GB";
                }
            }
        });
    }

    private async Task<MediaFile?> FindNextEpisodeMediaFileAsync(Episode currentEpisode)
    {
        if (_episodeRepository == null)
        {
            return null;
        }

        var orderedEpisodes = await _episodeRepository.GetBySeriesIdAsync(currentEpisode.SeriesId).ConfigureAwait(false);
        int currentIndex = orderedEpisodes.FindIndex(item => item.Id == currentEpisode.Id);
        if (currentIndex < 0 || currentIndex + 1 >= orderedEpisodes.Count)
        {
            return null;
        }

        var nextEpisode = orderedEpisodes[currentIndex + 1];
        var mediaFiles = await _mediaFileRepository.GetByEpisodeIdAsync(nextEpisode.Id).ConfigureAwait(false);
        return mediaFiles.FirstOrDefault(file => !file.IsMissing && File.Exists(file.FilePath));
    }

    public async Task PlayNextEpisodeAsync()
    {
        if (Interlocked.CompareExchange(ref _isStartingNextEpisode, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var nextEpisodeMediaFile = _nextEpisodeMediaFile;
            if (nextEpisodeMediaFile == null)
            {
                return;
            }

            _nextEpisodeMediaFile = null;
            OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));

            if (nextEpisodeMediaFile.IsMissing || !File.Exists(nextEpisodeMediaFile.FilePath))
            {
                return;
            }

            await InitializeAsync(nextEpisodeMediaFile.FilePath, episodeId: nextEpisodeMediaFile.EpisodeId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start the next TV episode.");
        }
        finally
        {
            Interlocked.Exchange(ref _isStartingNextEpisode, 0);
        }
    }

    public void OnPlayPause()
    {
        _playerService.TogglePlayPause();
        TriggerInteraction();
    }

    public void BeginSeek()
    {
        _isDraggingSlider = true;
        HideHudFeedback(immediate: true);
        TriggerInteraction();
    }

    public void SeekPreview(double ratio)
    {
        _isDraggingSlider = true;
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        ProgressRatio = ratio;

        if (_durationMs > 0)
        {
            var previewMs = (long)Math.Round(ratio * _durationMs);
            PositionMs = previewMs;
            CurrentTimeDisplay = FormatTime(previewMs);
            var remaining = Math.Max(0, _durationMs - previewMs);
            RemainingTimeDisplay = $"-{FormatTime(remaining)}";

            // Fluid live video scrubbing via non-blocking coalesced background seek
            _playerService.Seek(previewMs);
        }

        TriggerInteraction();
    }

    public void EndSeek(double ratio)
    {
        _isDraggingSlider = false;
        SeekToRatio(ratio);
    }

    public void SeekToRatio(double ratio)
    {
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        ProgressRatio = ratio;

        if (_durationMs > 0)
        {
            var targetMs = (long)Math.Round(ratio * _durationMs);
            PositionMs = targetMs;
            CurrentTimeDisplay = FormatTime(targetMs);
            var remaining = Math.Max(0, _durationMs - targetMs);
            RemainingTimeDisplay = $"-{FormatTime(remaining)}";
            _playerService.Seek(targetMs);
        }

        HideHudFeedback(immediate: true);
        TriggerInteraction();
    }

    public void SeekRelative(long deltaMs)
    {
        ApplySeekRelative(deltaMs);
        HideHudFeedback(immediate: true);
        TriggerInteraction();
    }

    private void ApplySeekRelative(long deltaMs)
    {
        if (_durationMs > 0)
        {
            var newPos = Math.Clamp(_positionMs + deltaMs, 0, _durationMs);
            PositionMs = newPos;
            CurrentTimeDisplay = FormatTime(newPos);
            var remaining = Math.Max(0, _durationMs - newPos);
            RemainingTimeDisplay = $"-{FormatTime(remaining)}";
            ProgressRatio = (double)newPos / _durationMs;
        }

        _playerService.SeekRelative(deltaMs);
    }

    public void OnToggleMute()
    {
        _playerService.ToggleMute();
        IsMuted = _playerService.IsMuted;
        HideHudFeedback(immediate: true);
        TriggerInteraction();
    }

    public void SetVolume(int volume)
    {
        _playerService.SetVolume(volume);
        Volume = _playerService.Volume;
        IsMuted = _playerService.IsMuted;
        OnPropertyChanged(nameof(VolumePercentDisplay));
        HideHudFeedback(immediate: true);
        TriggerInteraction();
    }

    /// <summary>
    /// Keyboard volume step. Adjusts the volume by <paramref name="step"/> percent and reports the
    /// resulting level in the compact indicator instead of revealing the full HUD.
    /// </summary>
    public void StepVolume(int step)
    {
        _playerService.SetVolume(Volume + step);
        Volume = _playerService.Volume;
        IsMuted = _playerService.IsMuted;
        OnPropertyChanged(nameof(VolumePercentDisplay));

        // Show the actual resulting level, and the mute glyph when the level is muted or zero
        ShowHudFeedback(HudFeedbackKind.Volume, VolumeGlyph, $"{Volume}%");
    }

    /// <summary>
    /// Keyboard seek step. Applies the same delta the transport commands use, then reports the
    /// direction and the seconds actually applied in the compact indicator.
    /// </summary>
    public void StepSeek(long deltaMs)
    {
        // Apply the seek directly without TriggerInteraction so keyboard seeking never reveals the full HUD.
        ApplySeekRelative(deltaMs);
        var seconds = (int)Math.Round(Math.Abs(deltaMs) / 1000.0);
        var glyph = deltaMs >= 0 ? "\uE72A" : "\uE72B";
        var text = deltaMs >= 0 ? $"+{seconds}s" : $"-{seconds}s";
        ShowHudFeedback(
            deltaMs >= 0 ? HudFeedbackKind.SeekForward : HudFeedbackKind.SeekBackward,
            glyph,
            text);
    }

    /// <summary>
    /// Shows the compact volume, seek or speed indicator without revealing the full HUD.
    /// Repeated input replaces the value and restarts the dismissal countdown on the same element.
    /// </summary>
    public void ShowHudFeedback(HudFeedbackKind kind, string glyph, string text)
    {
        if (_disposed)
        {
            return;
        }

        void Apply()
        {
            if (_disposed)
            {
                return;
            }

            HudFeedbackKind = kind;
            HudFeedbackGlyph = glyph;
            HudFeedbackText = text;
            IsHudFeedbackVisible = true;

            long generation;
            lock (_hudTimerLock)
            {
                generation = ++_hudFeedbackGeneration;
            }

            _hudFeedbackTimer?.Dispose();
            _hudFeedbackTimer = new System.Threading.Timer(_ =>
            {
                RunOnUi(() =>
                {
                    long current;
                    lock (_hudTimerLock)
                    {
                        current = _hudFeedbackGeneration;
                    }

                    // A newer input restarted the countdown, so this tick must not hide it
                    if (current == generation)
                    {
                        IsHudFeedbackVisible = false;
                    }
                });
            }, null, (int)HudFeedbackTimeout.TotalMilliseconds, System.Threading.Timeout.Infinite);
        }

        RunOnUi(Apply);
    }

    /// <summary>
    /// Cancels any pending dismissal and hides the indicator. Used when the full HUD appears or the
    /// window closes, so no timer survives the playback view.
    /// </summary>
    public void HideHudFeedback(bool immediate)
    {
        lock (_hudTimerLock)
        {
            _hudFeedbackGeneration++;
            _hudFeedbackTimer?.Dispose();
            _hudFeedbackTimer = null;
        }

        if (immediate)
        {
            IsHudFeedbackVisible = false;
        }
    }

    public void ShowVolumeFeedback(string text)
    {
        ShowHudFeedback(HudFeedbackKind.Volume, VolumeGlyph, text);
    }

    public void IncreaseVolume(int step = 5)
    {
        SetVolume(Volume + step);
    }

    public void DecreaseVolume(int step = 5)
    {
        SetVolume(Volume - step);
    }

    public void SeekToPercentage(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        SeekToRatio(percent / 100.0);
    }

    public void SetAudioDelay(long delayMs)
    {
        _playerService.SetAudioDelay(delayMs);
        AudioDelayMs = _playerService.AudioDelayMs;
        TriggerInteraction();
    }

    public void AdjustAudioDelay(long deltaMs)
    {
        _playerService.AdjustAudioDelay(deltaMs);
        AudioDelayMs = _playerService.AudioDelayMs;
        TriggerInteraction();
    }

    public async Task LoadExternalAudioAsync()
    {
        if (_filePickerService == null) return;

        var extensions = new[] { ".mka", ".mkv", ".aac", ".ac3", ".mp3", ".m4a", ".wav", ".flac", ".ogg", ".opus" };
        var pickedPath = await _filePickerService.PickOpenFileAsync("Select External Audio File", extensions);
        if (!string.IsNullOrEmpty(pickedPath))
        {
            var success = await _playerService.AddExternalAudioAsync(pickedPath);
            if (success)
            {
                ExternalAudioPath = pickedPath;
                TriggerInteraction();
            }
        }
    }

    public async Task RemoveExternalAudioAsync()
    {
        var success = await _playerService.RemoveExternalAudioAsync();
        if (success)
        {
            ExternalAudioPath = null;
            TriggerInteraction();
        }
    }

    public async Task LoadExternalSubtitleAsync()
    {
        if (_filePickerService == null) return;

        var extensions = new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub" };
        var pickedPath = await _filePickerService.PickOpenFileAsync("Select Subtitle File", extensions);
        if (!string.IsNullOrEmpty(pickedPath))
        {
            var success = await _playerService.AddExternalSubtitleAsync(pickedPath);
            if (success)
            {
                ExternalSubtitlePath = pickedPath;
                TriggerInteraction();
            }
        }
    }

    public async Task RemoveExternalSubtitleAsync()
    {
        var success = await _playerService.RemoveExternalSubtitleAsync();
        if (success)
        {
            ExternalSubtitlePath = null;
            TriggerInteraction();
        }
    }

    public async Task SetSubtitleFontSizeAsync(SubtitleFontSize size)
    {
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings;
        _subtitleSettings.FontSize = size;
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    public async Task SetSubtitleColorAsync(SubtitleColor color)
    {
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings;
        _subtitleSettings.Color = color;
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    public async Task SetSubtitleOutlineAsync(SubtitleOutline outline)
    {
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings;
        _subtitleSettings.Outline = outline;
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    public async Task SetSubtitleBackgroundAsync(SubtitleBackground background)
    {
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings;
        _subtitleSettings.Background = background;
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    public async Task SetSubtitlePositionAsync(SubtitlePosition position)
    {
        _subtitleSettings = _subtitleSettingsService?.GetSettings() ?? _subtitleSettings;
        _subtitleSettings.Position = position;
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    public async Task ResetSubtitleSettingsAsync()
    {
        _subtitleSettings = new SubtitleSettings();
        if (_subtitleSettingsService != null)
        {
            await _subtitleSettingsService.SaveSettingsAsync(_subtitleSettings).ConfigureAwait(false);
        }
        NotifySubtitleSettingsChanged();
        await _playerService.ApplySubtitleSettingsAsync(_subtitleSettings);
        TriggerInteraction();
    }

    private void OnPlayerAudioDelayChanged(long delayMs)
    {
        RunOnUi(() =>
        {
            AudioDelayMs = delayMs;
        });
    }

    private void OnPlayerSubtitleSettingsChanged()
    {
        RunOnUi(() =>
        {
            _subtitleSettings = _playerService.CurrentSubtitleSettings;
            NotifySubtitleSettingsChanged();
        });
    }

    private void NotifySubtitleSettingsChanged()
    {
        OnPropertyChanged(nameof(SubtitleSettings));
        OnPropertyChanged(nameof(SubtitleFontSize));
        OnPropertyChanged(nameof(SubtitleColor));
        OnPropertyChanged(nameof(SubtitleOutline));
        OnPropertyChanged(nameof(SubtitleBackground));
        OnPropertyChanged(nameof(SubtitlePosition));
    }

    public void OnToggleFullscreen()
    {
        IsFullscreen = !IsFullscreen;
        FullscreenToggled?.Invoke(IsFullscreen);
        TriggerInteraction();
    }

    public void SelectAudioTrack(PlayerTrackInfo? track)
    {
        if (track == null) return;
        _playerService.SetAudioTrack(track.Id);
        IsAudioMenuOpen = false;
        TriggerInteraction();
    }

    public void SelectSubtitleTrack(PlayerTrackInfo? track)
    {
        if (track == null) return;
        _playerService.SetSubtitleTrack(track.Id);
        IsSubtitleMenuOpen = false;
        TriggerInteraction();
    }

    public void BeginControlInteraction()
    {
        _isInteractingWithControls = true;
        TriggerInteraction();
    }

    public void EndControlInteraction()
    {
        _isInteractingWithControls = false;
        TriggerInteraction();
    }

    public void TriggerInteraction()
    {
        lock (_hudTimerLock)
        {
            if (_disposed)
            {
                return;
            }

            _hudActivityGeneration++;
            _hudInactivityTimer.Interval = GetHudInactivityTimeout();
            _hudInactivityTimer.StartOrReset();
        }

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                IsControlsVisible = true;
            }
        });
    }

    /// <summary>
    /// Playing hides the HUD after 1 second of inactivity; Paused keeps it for 10 seconds so the
    /// controls stay available while the picture is still.
    /// </summary>
    private TimeSpan GetHudInactivityTimeout()
    {
        return _isPlaying ? HudInactivityTimeout : HudPausedInactivityTimeout;
    }

    /// <summary>
    /// Re-arms the single HUD timer with the delay for the current playback state, so a Playing/Paused
    /// transition takes effect immediately. It never shows a hidden HUD; it only changes the countdown
    /// of a HUD that is already visible.
    /// </summary>
    private void RestartHudInactivityForPlaybackState()
    {
        lock (_hudTimerLock)
        {
            if (_disposed || !_isControlsVisible)
            {
                return;
            }

            _hudActivityGeneration++;
            _hudInactivityTimer.Interval = GetHudInactivityTimeout();
            _hudInactivityTimer.StartOrReset();
        }
    }

    public void StopHudInactivityTimer()
    {
        lock (_hudTimerLock)
        {
            if (_disposed)
            {
                return;
            }

            _hudActivityGeneration++;
            _isInteractingWithControls = false;
            _hudInactivityTimer.Stop();
        }
    }

    private bool CanAutoHideHud()
    {
        return !HasError &&
               !IsAudioMenuOpen &&
               !IsSubtitleMenuOpen &&
               !IsInfoOpen &&
               !IsDraggingSlider &&
               !_isInteractingWithControls;
    }

    private void OnHudInactivityTimerElapsed(object? sender, EventArgs e)
    {
        long elapsedGeneration;
        lock (_hudTimerLock)
        {
            if (_disposed)
            {
                return;
            }

            elapsedGeneration = _hudActivityGeneration;
        }

        RunOnUi(() => TryAutoHideHud(elapsedGeneration));
    }

    private void TryAutoHideHud(long elapsedGeneration)
    {
        lock (_hudTimerLock)
        {
            if (_disposed || elapsedGeneration != _hudActivityGeneration)
            {
                return;
            }
        }

        if (CanAutoHideHud())
        {
            IsControlsVisible = false;
        }
    }

    public async Task StopPlaybackAsync()
    {
        CancelPlaybackSession();

        // Playback is over, so the floating presentation must not outlive it. The window closes its mini
        // player as part of the same transition; the stop that follows owns the session teardown.
        if (IsMiniPlayerActive)
        {
            MiniPlayerRequested?.Invoke(false);
            ApplyMiniPlayerState(false);
        }

        var externalBookmark = CreateExternalBookmark();
        var isExternalSource = _mediaFileId <= 0 && !string.IsNullOrWhiteSpace(_filePath);
        var externalSource = _filePath;
        var externalIsOnline = _isOnlinePlayback;

        await _saveProgressLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await SaveProgressAsync(isFinished: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save playback progress on stop.");
        }
        finally
        {
            _isDraggingSlider = false;
            try
            {
                await _playerService.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Non-fatal error stopping player service.");
            }
            StopHudInactivityTimer();

            RunOnUi(() =>
            {
                _episodePlayerState = _playerService.State;
                OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
                _powerManager?.SetPlaying(this, false);

                // External videos are never imported into the library; the corner chip carries their resume point.
                if (externalBookmark != null)
                {
                    ExternalPlaybackBookmarkCreated?.Invoke(externalBookmark);
                }
                else if (isExternalSource)
                {
                    ExternalPlaybackFinished?.Invoke(externalSource, externalIsOnline);
                }

                if (IsFullscreen)
                {
                    IsFullscreen = false;
                    FullscreenToggled?.Invoke(false);
                }
            });
            _saveProgressLock.Release();
        }
    }

    /// <summary>
    /// Returns a session-only Continue Watching bookmark when a non-library video is stopped mid-way.
    /// Library media is handled by the SQLite Continue Watching row and returns null here.
    /// </summary>
    public ExternalPlaybackBookmark? CreateExternalBookmark()
    {
        var title = _isOnlinePlayback ? MovieTitle : Path.GetFileNameWithoutExtension(_filePath);
        return ExternalPlaybackBookmark.TryCreate(
            _filePath,
            _isOnlinePlayback,
            title,
            _positionMs,
            _durationMs,
            _playerService.IsSeekable,
            _mediaFileId,
            _episodePlayerState);
    }

    public void StopPlayback()
    {
        _ = StopPlaybackAsync();
    }

    public async void OnBack()
    {
        await StopPlaybackAsync().ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (_isOnlinePlayback)
            {
                NavigationRequested?.Invoke("Online Streaming");
            }
            else if (_seriesId > 0)
            {
                NavigationRequested?.Invoke($"SeriesDetails:{_seriesId}");
            }
            else if (_episodeId > 0)
            {
                NavigationRequested?.Invoke("TVShows");
            }
            else
            {
                NavigationRequested?.Invoke(_movieId > 0 ? $"MovieDetails:{_movieId}" : "Movies");
            }
        });
    }

    private async Task SaveProgressAsync(bool isFinished)
    {
        if (_mediaFileId <= 0 || _durationMs <= 0) return;

        try
        {
            var posTicks = _positionMs * TimeSpan.TicksPerMillisecond;
            var durTicks = _durationMs * TimeSpan.TicksPerMillisecond;

            // If user watched more than 92% of the film, consider it finished
            if (!isFinished && _progressRatio >= 0.92)
            {
                isFinished = true;
            }

            await _progressRepository.SaveProgressAsync(_mediaFileId, _movieId > 0 ? _movieId : null, posTicks, durTicks, isFinished, _episodeId > 0 ? _episodeId : null);
            _lastSavedProgressTime = DateTime.UtcNow;
            _logger.LogDebug("Saved playback progress for media file {FileId}: {Pos} / {Dur}", _mediaFileId, _positionMs, _durationMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist playback progress to SQLite.");
        }
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(action);
        }
        else
        {
            action();
        }
    }

    private void OnPlayerStateChanged(PlayerState state)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            _powerManager?.SetPlaying(this, _playerService.State == PlayerState.Playing);
            _episodePlayerState = state;
            OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
            IsPlaying = state == PlayerState.Playing;
            if (state == PlayerState.Playing)
            {
                HasError = false;
            }
        });
    }

    private void OnPlayerPositionChanged(long positionMs, float ratio)
    {
        RunOnUi(() =>
        {
            PositionMs = positionMs;

            // When user is actively dragging the slider, do not overwrite the user's drag preview!
            if (!_isDraggingSlider)
            {
                _isUpdatingFromPlayer = true;
                try
                {
                    ProgressRatio = ratio;
                    CurrentTimeDisplay = FormatTime(positionMs);
                    if (_durationMs > 0)
                    {
                        var remaining = Math.Max(0, _durationMs - positionMs);
                        RemainingTimeDisplay = $"-{FormatTime(remaining)}";
                    }
                }
                finally
                {
                    _isUpdatingFromPlayer = false;
                }
            }

            // Periodically save progress to database every 5 seconds (only when playing and not dragging)
            if (!_isDraggingSlider && (DateTime.UtcNow - _lastSavedProgressTime).TotalSeconds >= 5)
            {
                if (_saveProgressLock.Wait(0))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await SaveProgressAsync(isFinished: false);
                        }
                        finally
                        {
                            _saveProgressLock.Release();
                        }
                    });
                }
            }
        });
    }

    private void OnPlayerDurationChanged(long durationMs)
    {
        RunOnUi(() =>
        {
            DurationMs = durationMs;
            _episodePlaybackDurationKnown = durationMs > 0;
            OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
            DurationDisplay = FormatTime(durationMs);
            var remaining = Math.Max(0, _durationMs - _positionMs);
            RemainingTimeDisplay = $"-{FormatTime(remaining)}";
        });
    }

    private void OnPlayerTracksChanged()
    {
        RunOnUi(() =>
        {
            AudioTracks.Clear();
            foreach (var a in _playerService.AudioTracks)
            {
                AudioTracks.Add(a);
            }

            SubtitleTracks.Clear();
            foreach (var s in _playerService.SubtitleTracks)
            {
                SubtitleTracks.Add(s);
            }
        });
    }

    private void OnPlayerPlaybackError(string message)
    {
        RunOnUi(() =>
        {
            // A failure must be visible in the original playback window, not hidden behind a mini
            // player still showing the last frame, so the video returns to that same window first.
            LeaveMiniPlayerForPlaybackStateChange();
            HasError = true;
            ErrorMessage = message;
            IsPlaying = false;
            StopHudInactivityTimer();
            IsControlsVisible = true;
        });
    }

    /// <summary>
    /// Leaves the Floating Mini Player when playback ends or fails, so the original playback window
    /// shows the ended state or the error itself. The window restores the video into the same original
    /// window; nothing is reopened or restarted here.
    /// </summary>
    private void LeaveMiniPlayerForPlaybackStateChange()
    {
        if (!IsMiniPlayerActive)
        {
            return;
        }

        MiniPlayerRequested?.Invoke(false);
        ApplyMiniPlayerState(false);
    }

    private List<(string FilePath, int? MovieId, string Title)> _playlistQueue = new();
    private int _playlistIndex = -1;

    public bool HasPlaylistQueue => _playlistQueue.Count > 1;
    public bool HasNextInPlaylist => _playlistQueue.Count > 0 && _playlistIndex < _playlistQueue.Count - 1;
    public bool HasPreviousInPlaylist => _playlistQueue.Count > 0 && _playlistIndex > 0;
    public string PlaylistProgressDisplay => _playlistQueue.Count > 0 ? $"{_playlistIndex + 1} of {_playlistQueue.Count}" : string.Empty;

    public async Task InitializeWithPlaylistAsync(string filePath, int? movieId, List<(string FilePath, int? MovieId, string Title)> queue, int startIndex)
    {
        _playlistQueue = queue ?? new();
        _playlistIndex = startIndex;
        OnPropertyChanged(nameof(HasPlaylistQueue));
        OnPropertyChanged(nameof(HasNextInPlaylist));
        OnPropertyChanged(nameof(HasPreviousInPlaylist));
        OnPropertyChanged(nameof(PlaylistProgressDisplay));

        await InitializeAsync(filePath, movieId, null).ConfigureAwait(false);
    }

    public async Task PlayNextInPlaylistAsync()
    {
        if (HasNextInPlaylist)
        {
            _playlistIndex++;
            OnPropertyChanged(nameof(HasNextInPlaylist));
            OnPropertyChanged(nameof(HasPreviousInPlaylist));
            OnPropertyChanged(nameof(PlaylistProgressDisplay));

            var next = _playlistQueue[_playlistIndex];
            await InitializeAsync(next.FilePath, next.MovieId, null).ConfigureAwait(false);
        }
    }

    public async Task PlayPreviousInPlaylistAsync()
    {
        if (HasPreviousInPlaylist)
        {
            _playlistIndex--;
            OnPropertyChanged(nameof(HasNextInPlaylist));
            OnPropertyChanged(nameof(HasPreviousInPlaylist));
            OnPropertyChanged(nameof(PlaylistProgressDisplay));

            var prev = _playlistQueue[_playlistIndex];
            await InitializeAsync(prev.FilePath, prev.MovieId, null).ConfigureAwait(false);
        }
    }

    private void OnPlayerMediaEnded()
    {
        RunOnUi(async () =>
        {
            // When the media ends in the mini player, the video returns to the original playback
            // window so the ended state (and any next episode action) is visible there; a queued
            // next item then plays in that same window.
            LeaveMiniPlayerForPlaybackStateChange();

            await SaveProgressAsync(isFinished: true);
            _episodePlayerState = PlayerState.Ended;
            OnPropertyChanged(nameof(IsNextEpisodeButtonVisible));
            _powerManager?.SetPlaying(this, false);
            if (_mediaFileId <= 0 && !string.IsNullOrWhiteSpace(_filePath))
            {
                ExternalPlaybackFinished?.Invoke(_filePath, _isOnlinePlayback);
            }

            if (HasNextInPlaylist)
            {
                await PlayNextInPlaylistAsync();
            }
            else
            {
                IsPlaying = false;
                TriggerInteraction();
            }
        });
    }

    public void IncreaseSpeed()
    {
        var next = (float)Math.Round(Math.Min(2.0f, PlaybackRate + 0.1f), 1);
        SetPlaybackRate(next);
    }

    public void DecreaseSpeed()
    {
        var next = (float)Math.Round(Math.Max(0.1f, PlaybackRate - 0.1f), 1);
        SetPlaybackRate(next);
    }

    /// <summary>
    /// Keyboard speed step: applies the relative change and reports the resulting rate in the compact indicator.
    /// </summary>
    public void StepSpeed(float delta)
    {
        var next = (float)Math.Round(Math.Clamp(PlaybackRate + delta, 0.1f, 2.0f), 1);
        StepPlaybackRate(next);
    }

    /// <summary>
    /// Applies an exact playback rate without revealing the full HUD, then reports the rate the player accepted.
    /// </summary>
    public void StepPlaybackRate(float rate)
    {
        ApplyPlaybackRate(rate);
        var actual = PlaybackRate;
        SpeedHudText = $"{actual:0.0}x";
        ShowHudFeedback(HudFeedbackKind.Speed, "\uEC48", $"{actual:0.0}x");
    }

    private void ApplyPlaybackRate(float rate)
    {
        rate = (float)Math.Round(Math.Clamp(rate, 0.1f, 2.0f), 1);
        _playerService.SetPlaybackRate(rate);
        PlaybackRate = (float)Math.Round(Math.Clamp(_playerService.PlaybackRate, 0.1f, 2.0f), 1);
    }

    public void SetPlaybackRate(float rate)
    {
        ApplyPlaybackRate(rate);
        ShowSpeedHud($"{PlaybackRate:0.0}x");
        TriggerInteraction();
        HideHudFeedback(immediate: true);
    }

    public void ShowSpeedFeedback(string text)
    {
        ShowHudFeedback(HudFeedbackKind.Speed, "\uEC48", text);
    }

    private void ShowSpeedHud(string text)
    {
        SpeedHudText = text;
        IsSpeedHudVisible = true;
        _speedHudTimer?.Dispose();
        _speedHudTimer = new System.Threading.Timer(_ =>
        {
            RunOnUi(() => IsSpeedHudVisible = false);
        }, null, 2000, System.Threading.Timeout.Infinite);
    }


    private void OnPlayerPlaybackRateChanged(float rate)
    {
        RunOnUi(() =>
        {
            PlaybackRate = rate;
        });
    }

    private void OnPlayerVolumeChanged(int volume, bool isMuted)
    {
        RunOnUi(() =>
        {
            Volume = volume;
            IsMuted = isMuted;
            OnPropertyChanged(nameof(VolumePercentDisplay));
        });
    }

    public static string FormatTime(long milliseconds)
    {
        if (milliseconds < 0) milliseconds = 0;
        var ts = TimeSpan.FromMilliseconds(milliseconds);
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
        return $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void OnThemeSettingsChanged(ThemeSettings settings)
    {
        var next = PlayerHudAppearanceHelper.Sanitize(settings.PlayerHudAppearance);
        var nextStyle = PlayerHudStyleHelper.Sanitize(settings.PlayerHudStyle);
        var nextSizePercent = PlayerHudSizeHelper.Sanitize(settings.PlayerHudSizePercent);
        RunOnUi(() =>
        {
            if (!_disposed)
            {
                if (!_hudAppearanceOverride.HasValue)
                {
                    HudAppearance = next;
                }

                HudStyle = nextStyle;
                HudSizePercent = nextSizePercent;
            }
        });
    }

    public void Dispose()
    {
        lock (_hudTimerLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hudActivityGeneration++;
            _hudInactivityTimer.Elapsed -= OnHudInactivityTimerElapsed;
            _hudInactivityTimer.Stop();
            _hudInactivityTimer.Dispose();
        }

        if (_themeSettingsService != null)
        {
            _themeSettingsService.SettingsChanged -= OnThemeSettingsChanged;
        }

        CancelPlaybackSession();
        UnhookPlayerEvents();
        _powerManager?.SetPlaying(this, false);
        if (_playerService.State != PlayerState.Idle && _playerService.State != PlayerState.Stopped)
        {
            _playerService.Stop();
        }
        HideHudFeedback(immediate: true);
        _speedHudTimer?.Dispose();
        _saveProgressLock.Dispose();
    }
}
