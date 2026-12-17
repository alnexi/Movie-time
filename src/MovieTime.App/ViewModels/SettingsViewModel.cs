using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.Core;
using MovieTime.Core.Library;
using MovieTime.Core.Library.Models;
using MovieTime.Core.Theme;
using MovieTime.Core.Updates;

namespace MovieTime.App.ViewModels;

/// <summary>
/// ViewModel managing the Settings and Multi-Drive MLibrary management system,
/// the Celestial Pixel Dither theme experience, and native Software Updates.
/// </summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IMLibraryManagerService _libraryManager;
    private readonly IThemeManagerService? _themeManager;
    private readonly IThemeSettingsService? _themeSettingsService;
    private readonly MovieTime.Core.Library.ILibraryAutoSyncService? _autoSyncService;
    private readonly IUpdateService? _updateService;
    private readonly IUpdateApplicationLifecycle? _updateLifecycle;
    private readonly IDispatcherService? _dispatcher;
    private readonly ILogger<SettingsViewModel> _logger;

    private int _selectedTabIndex = 0; // 0 = General / Storage, 1 = Theme Experience, 2 = Software Updates, 3 = Player
    private PlayerHudAppearance _playerHudAppearance = PlayerHudAppearance.Tinted;
    private PlayerHudStyle _playerHudStyle = PlayerHudStyleHelper.Default;
    private int _playerHudSizePercent = PlayerHudSizeHelper.Default;
    private bool _miniPlayerAlwaysOnTop = true;
    private bool _isLoading;
    private bool _isScanning;
    private bool _isAddDialogOpen;
    private bool _confirmCreateFolder;
    private string? _statusMessage;
    private DriveStorageInfo? _selectedDrive;
    private MLibraryRegistrationPreview? _currentPreview;

    private UpdateStateSnapshot _updateState = new();
    private bool _isInstallConfirmationOpen;
    private bool _autoOpenConfirmationAfterDownload;
    private bool _disposed;

    public event Action<string>? NavigationRequested;

    public IThemeManagerService? ThemeManager => _themeManager;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                OnPropertyChanged(nameof(IsGeneralTabSelected));
                OnPropertyChanged(nameof(IsThemeTabSelected));
                OnPropertyChanged(nameof(IsUpdatesTabSelected));
                OnPropertyChanged(nameof(IsPlayerTabSelected));
            }
        }
    }

    public bool IsGeneralTabSelected => _selectedTabIndex == 0;
    public bool IsThemeTabSelected => _selectedTabIndex == 1;
    public bool IsUpdatesTabSelected => _selectedTabIndex == 2;
    public bool IsPlayerTabSelected => _selectedTabIndex == 3;

    public ICommand SelectGeneralTabCommand { get; }
    public ICommand SelectThemeTabCommand { get; }
    public ICommand SelectUpdatesTabCommand { get; }
    public ICommand SelectPlayerTabCommand { get; }

    public PlayerHudAppearance PlayerHudAppearance
    {
        get => _playerHudAppearance;
        private set
        {
            var sanitized = PlayerHudAppearanceHelper.Sanitize(value);
            if (SetProperty(ref _playerHudAppearance, sanitized))
            {
                OnPropertyChanged(nameof(IsTintedHudSelected));
                OnPropertyChanged(nameof(IsTransparentHudSelected));
                OnPropertyChanged(nameof(ActiveHudAppearanceDisplayName));
            }
        }
    }

    public bool IsTintedHudSelected
    {
        get => _playerHudAppearance == PlayerHudAppearance.Tinted;
        set
        {
            if (value && _playerHudAppearance != PlayerHudAppearance.Tinted)
            {
                _ = SetPlayerHudAppearanceAsync(PlayerHudAppearance.Tinted);
            }
        }
    }

    public bool IsTransparentHudSelected
    {
        get => _playerHudAppearance == PlayerHudAppearance.Transparent;
        set
        {
            if (value && _playerHudAppearance != PlayerHudAppearance.Transparent)
            {
                _ = SetPlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
            }
        }
    }

    public string ActiveHudAppearanceDisplayName => _playerHudAppearance == PlayerHudAppearance.Transparent
        ? "Liquid Glass"
        : "Tinted";

    public ICommand SetTintedHudCommand { get; }
    public ICommand SetTransparentHudCommand { get; }

    /// <summary>
    /// Layout style for the player HUD, persisted independently from <see cref="PlayerHudAppearance"/>.
    /// </summary>
    public PlayerHudStyle PlayerHudStyle
    {
        get => _playerHudStyle;
        private set
        {
            var sanitized = PlayerHudStyleHelper.Sanitize(value);
            if (SetProperty(ref _playerHudStyle, sanitized))
            {
                OnPropertyChanged(nameof(IsClassicHudStyleSelected));
                OnPropertyChanged(nameof(IsMinimalHudStyleSelected));
                OnPropertyChanged(nameof(ActiveHudStyleDisplayName));
            }
        }
    }

    public bool IsClassicHudStyleSelected
    {
        get => _playerHudStyle == PlayerHudStyle.Classic;
        set
        {
            if (value && _playerHudStyle != PlayerHudStyle.Classic)
            {
                _ = SetPlayerHudStyleAsync(PlayerHudStyle.Classic);
            }
        }
    }

    public bool IsMinimalHudStyleSelected
    {
        get => _playerHudStyle == PlayerHudStyle.Minimal;
        set
        {
            if (value && _playerHudStyle != PlayerHudStyle.Minimal)
            {
                _ = SetPlayerHudStyleAsync(PlayerHudStyle.Minimal);
            }
        }
    }

    public string ActiveHudStyleDisplayName => _playerHudStyle == PlayerHudStyle.Minimal
        ? "Minimal"
        : "Classic";

    public ICommand SetClassicHudStyleCommand { get; }
    public ICommand SetMinimalHudStyleCommand { get; }

    public async Task SetPlayerHudStyleAsync(PlayerHudStyle style)
    {
        var sanitized = PlayerHudStyleHelper.Sanitize(style);
        SyncPlayerHudStyleOnUi(sanitized);

        if (_themeSettingsService != null)
        {
            await _themeSettingsService.UpdatePlayerHudStyleAsync(sanitized).ConfigureAwait(false);
        }
    }

    private void SyncPlayerHudStyleOnUi(PlayerHudStyle style)
    {
        void Apply()
        {
            if (_disposed) return;
            PlayerHudStyle = style;
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    public async Task SetPlayerHudAppearanceAsync(PlayerHudAppearance appearance)
    {
        var sanitized = PlayerHudAppearanceHelper.Sanitize(appearance);
        SyncPlayerHudAppearanceOnUi(sanitized);

        if (_themeSettingsService != null)
        {
            await _themeSettingsService.UpdatePlayerHudAppearanceAsync(sanitized).ConfigureAwait(false);
        }
    }

    private void SyncPlayerHudAppearanceOnUi(PlayerHudAppearance appearance)
    {
        void Apply()
        {
            if (_disposed) return;
            PlayerHudAppearance = appearance;
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    /// <summary>
    /// Size of the Minimal player HUD, persisted globally and applied live to every playback window.
    /// </summary>
    public int PlayerHudSizePercent
    {
        get => _playerHudSizePercent;
        private set
        {
            var sanitized = PlayerHudSizeHelper.Sanitize(value);
            if (SetProperty(ref _playerHudSizePercent, sanitized))
            {
                OnPropertyChanged(nameof(PlayerHudSizeValue));
                OnPropertyChanged(nameof(PlayerHudSizeDisplay));
                OnPropertyChanged(nameof(PlayerHudSizeRecommendedHint));
            }
        }
    }

    public double PlayerHudSizeValue
    {
        get => PlayerHudSizePercent;
        set => _ = SetPlayerHudSizeAsync(PlayerHudSizeHelper.Sanitize(value));
    }

    public string PlayerHudSizeDisplay => $"{PlayerHudSizePercent}%";

    /// <summary>
    /// Explains whether the current size is the recommended default or a saved custom choice,
    /// so the recommended default is visible in Settings without overwriting a user's preference.
    /// </summary>
    public string PlayerHudSizeRecommendedHint =>
        PlayerHudSizePercent == PlayerHudSizeHelper.Default
            ? "Using the recommended default."
            : $"Custom size (default is {PlayerHudSizeHelper.Default}%).";

    public async Task SetPlayerHudSizeAsync(int sizePercent)
    {
        var sanitized = PlayerHudSizeHelper.Sanitize(sizePercent);
        SyncPlayerHudSizeOnUi(sanitized);

        if (_themeSettingsService != null)
        {
            await _themeSettingsService.UpdatePlayerHudSizeAsync(sanitized).ConfigureAwait(false);
        }
    }

    private void SyncPlayerHudSizeOnUi(int sizePercent)
    {
        void Apply()
        {
            if (_disposed) return;
            PlayerHudSizePercent = sizePercent;
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    /// <summary>
    /// Whether the Floating Mini Player stays above other application windows. Persisted with the rest of the
    /// player preferences and applied live to every open playback window.
    /// </summary>
    public bool MiniPlayerAlwaysOnTop
    {
        get => _miniPlayerAlwaysOnTop;
        set
        {
            if (SetProperty(ref _miniPlayerAlwaysOnTop, value))
            {
                _ = SetMiniPlayerAlwaysOnTopAsync(value);
            }
        }
    }

    public async Task SetMiniPlayerAlwaysOnTopAsync(bool alwaysOnTop)
    {
        SyncMiniPlayerAlwaysOnTopOnUi(alwaysOnTop);

        if (_themeSettingsService != null)
        {
            await _themeSettingsService.UpdateMiniPlayerAlwaysOnTopAsync(alwaysOnTop).ConfigureAwait(false);
        }
    }

    private void SyncMiniPlayerAlwaysOnTopOnUi(bool alwaysOnTop)
    {
        void Apply()
        {
            if (_disposed) return;
            MiniPlayerAlwaysOnTop = alwaysOnTop;
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    public double CurrentThemeValue => _themeManager?.CurrentThemeValue ?? 1.0;
    public AppThemeMode CurrentThemeMode => _themeManager?.CurrentMode ?? AppThemeMode.Night;
    public int ThemePercentageInt => (int)Math.Round(CurrentThemeValue * 100.0);
    public string ThemePercentageText => $"{ThemePercentageInt}%";

    public string ThemeModeTitle => CurrentThemeMode switch
    {
        AppThemeMode.Day => "Day \u2022 Sunlit Light",
        AppThemeMode.Twilight => "Twilight \u2022 Warm Sunset Glow",
        _ => "Night \u2022 Obsidian Midnight"
    };

    public string ThemeDescription => CurrentThemeValue switch
    {
        <= 0.10 => "0–10% (Day): Boat rides high above the water. Vibrant emerald green waters, bright sunlight highlights, light weathered wood boat, white seagull, crisp light theme.",
        <= 0.35 => "11–35%: Boat begins lowering into the water. Lower hull plunges into green waters, warm afternoon sun, subtle wake displacement ripples.",
        <= 0.65 => "36–65% (Twilight): Boat is half submerged. Waterline crosses mid-hull planks, golden amber sunset atmosphere, warm teak boat, atmospheric twilight ambiance.",
        <= 0.85 => "66–85%: Boat is deeply submerged. Water reacts around the hull, gunwales near water surface, deep twilight-to-navy gradient.",
        _ => "86–100% (Night): Boat reaches final sinking state. Deep obsidian navy waters, shimmering moonlight reflection column, dark silhouette boat, signature cinematic dark theme."
    };

    public void SetThemePercentage(int percentage)
    {
        var clamped = Math.Clamp(percentage / 100.0, 0.0, 1.0);
        _themeManager?.SetThemeValue(clamped);
    }

    public bool ReducedMotion
    {
        get => _themeManager?.ReducedMotion ?? false;
        set
        {
            if (_themeManager != null && _themeManager.ReducedMotion != value)
            {
                _ = _themeManager.SetReducedMotionAsync(value);
                OnPropertyChanged(nameof(ReducedMotion));
            }
        }
    }

    public bool AmbientAnimationEnabled
    {
        get => _themeManager?.AmbientAnimationEnabled ?? true;
        set
        {
            if (_themeManager != null && _themeManager.AmbientAnimationEnabled != value)
            {
                _ = _themeManager.SetAmbientAnimationAsync(value);
                OnPropertyChanged(nameof(AmbientAnimationEnabled));
            }
        }
    }

    public ICommand SetDayThemeCommand { get; }
    public ICommand SetTwilightThemeCommand { get; }
    public ICommand SetNightThemeCommand { get; }

    public ObservableCollection<RegisteredMLibraryViewModel> RegisteredLibraries { get; } = new();
    public ObservableCollection<DriveStorageInfo> AvailableDrives { get; } = new();

    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        set => SetProperty(ref _isScanning, value);
    }

    public bool IsAddDialogOpen
    {
        get => _isAddDialogOpen;
        set => SetProperty(ref _isAddDialogOpen, value);
    }

    public bool ConfirmCreateFolder
    {
        get => _confirmCreateFolder;
        set
        {
            if (SetProperty(ref _confirmCreateFolder, value))
            {
                OnPropertyChanged(nameof(CanConfirmAdd));
            }
        }
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
            }
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool IsLibraryEmpty => RegisteredLibraries.Count == 0;
    public bool HasRegisteredLibraries => RegisteredLibraries.Count > 0;

    public DriveStorageInfo? SelectedDrive
    {
        get => _selectedDrive;
        set
        {
            if (SetProperty(ref _selectedDrive, value))
            {
                _ = UpdateRegistrationPreviewAsync();
            }
        }
    }

    public MLibraryRegistrationPreview? CurrentPreview
    {
        get => _currentPreview;
        private set
        {
            if (SetProperty(ref _currentPreview, value))
            {
                OnPropertyChanged(nameof(CanConfirmAdd));
                OnPropertyChanged(nameof(PreviewTargetPath));
                OnPropertyChanged(nameof(PreviewFolderExists));
                OnPropertyChanged(nameof(PreviewNeedsCreation));
                OnPropertyChanged(nameof(PreviewErrorMessage));
                OnPropertyChanged(nameof(HasPreviewError));
            }
        }
    }

    public string PreviewTargetPath => CurrentPreview?.TargetPath ?? string.Empty;
    public bool PreviewFolderExists => CurrentPreview?.FolderAlreadyExists ?? false;
    public bool PreviewNeedsCreation => CurrentPreview != null && !CurrentPreview.FolderAlreadyExists && CurrentPreview.CanRegister;
    public string? PreviewErrorMessage => CurrentPreview?.ErrorMessage;
    public bool HasPreviewError => !string.IsNullOrWhiteSpace(CurrentPreview?.ErrorMessage);

    public bool CanConfirmAdd
    {
        get
        {
            if (CurrentPreview == null || !CurrentPreview.CanRegister) return false;
            if (CurrentPreview.FolderAlreadyExists) return true;
            return ConfirmCreateFolder;
        }
    }

    public ICommand LoadLibrariesCommand { get; }
    public ICommand OpenAddDialogCommand { get; }
    public ICommand CloseAddDialogCommand { get; }
    public ICommand ConfirmAddLibraryCommand { get; }
    public ICommand RemoveLibraryCommand { get; }
    public ICommand ToggleLibraryEnabledCommand { get; }
    public ICommand ScanAllLibrariesCommand { get; }
    public ICommand ScanSingleLibraryCommand { get; }
    public ICommand NavigateHomeCommand { get; }
    public ICommand NavigateMoviesCommand { get; }

    // ================= SOFTWARE UPDATES PROPERTIES & COMMANDS =================

    public bool AutoCheckForUpdates
    {
        get => _updateState.AutoCheckEnabled;
        set
        {
            if (_updateService != null && _updateState.AutoCheckEnabled != value)
            {
                _ = _updateService.SetAutoCheckEnabledAsync(value);
            }
        }
    }

    public bool ReceiveTestUpdates
    {
        get => _updateState.ReceiveTestUpdates;
        set
        {
            if (_updateService != null && _updateState.ReceiveTestUpdates != value)
            {
                _ = SetUpdateChannelAsync(value);
            }
        }
    }

    public UpdateChannel EffectiveUpdateChannel => _updateState.ActiveChannel;

    public UpdateChannel PreferredTestChannel =>
        UpdateChannelClassifier.SanitizePreferredTestChannel(_updateState.PreferredTestChannel);

    public bool IsPreReleaseChannelSelected
    {
        get => _updateState.ReceiveTestUpdates && PreferredTestChannel == UpdateChannel.PreRelease;
        set
        {
            if (value && (!_updateState.ReceiveTestUpdates || _updateState.ActiveChannel != UpdateChannel.PreRelease))
            {
                _ = SetUpdateChannelAsync(true, UpdateChannel.PreRelease);
            }
        }
    }

    public bool IsDeveloperBetaChannelSelected
    {
        get => _updateState.ReceiveTestUpdates && PreferredTestChannel == UpdateChannel.DeveloperBeta;
        set
        {
            if (value && (!_updateState.ReceiveTestUpdates || _updateState.ActiveChannel != UpdateChannel.DeveloperBeta))
            {
                _ = SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
            }
        }
    }

    public string ActiveChannelDisplayName =>
        UpdateChannelClassifier.GetDisplayName(_updateState.ActiveChannel);

    public Task SetUpdateChannelAsync(bool receiveTestUpdates, UpdateChannel? preferredTestChannel = null)
    {
        if (_updateService == null)
        {
            return Task.CompletedTask;
        }

        return _updateService.SetUpdateChannelAsync(receiveTestUpdates, preferredTestChannel);
    }

    public string CurrentInstalledVersionText => $"River v{_updateState.CurrentVersion}";

    public string LastUpdateCheckDisplay
    {
        get
        {
            var dt = _updateState.LastCheckedUtc ?? _updateState.LastSuccessfulCheckUtc;
            if (!dt.HasValue)
            {
                return "Not checked yet";
            }

            var local = dt.Value.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            if (local.Date == today)
            {
                return $"Today at {local:h:mm tt}";
            }
            if (local.Date == today.AddDays(-1))
            {
                return $"Yesterday at {local:h:mm tt}";
            }
            return local.ToString("MMM d, yyyy 'at' h:mm tt");
        }
    }

    public UpdateStatus UpdateStatus => _updateState.Status;

    public string UpdateStatusLabel => _updateState.Status switch
    {
        UpdateStatus.UpToDate => "Up to date",
        UpdateStatus.UpdateAvailable => "Update available",
        UpdateStatus.Checking => "Checking",
        UpdateStatus.Downloading => "Downloading",
        UpdateStatus.Verifying => "Verifying",
        UpdateStatus.ReadyToInstall => "Ready to install",
        UpdateStatus.InstallationInitiated => "Installation initiated",
        UpdateStatus.Failed => "Failed",
        UpdateStatus.Offline => "Offline",
        _ => "Up to date"
    };

    public string UpdateStatusDescription => _updateState.StatusMessage ?? "You are running the latest version of River.";

    public bool IsUpdateStatusUpToDate => _updateState.Status == UpdateStatus.UpToDate;
    public bool IsUpdateStatusAvailable => _updateState.Status == UpdateStatus.UpdateAvailable;
    public bool IsUpdateStatusChecking => _updateState.Status == UpdateStatus.Checking;
    public bool IsUpdateStatusDownloading => _updateState.Status == UpdateStatus.Downloading;
    public bool IsUpdateStatusVerifying => _updateState.Status == UpdateStatus.Verifying;
    public bool IsUpdateStatusReadyToInstall => _updateState.Status == UpdateStatus.ReadyToInstall;
    public bool IsUpdateStatusInitiated => _updateState.Status == UpdateStatus.InstallationInitiated;
    public bool IsUpdateStatusFailed => _updateState.Status == UpdateStatus.Failed;
    public bool IsUpdateStatusOffline => _updateState.Status == UpdateStatus.Offline;

    public bool HasUpdateAvailableBadge => _updateState.AvailableRelease != null && !_updateState.IsSkippedAvailableVersion;
    public bool HasAvailableRelease => _updateState.AvailableRelease != null;

    public string AvailableVersionText => _updateState.AvailableRelease != null
        ? $"v{_updateState.AvailableRelease.Version.NormalizedVersion}"
        : string.Empty;

    public string AvailableReleaseDateText => _updateState.AvailableRelease != null
        ? $"Published {_updateState.AvailableRelease.PublishedAtUtc.ToLocalTime():MMM d, yyyy}"
        : string.Empty;

    public string AvailableInstallerSizeText => _updateState.AvailableRelease is { InstallerSizeBytes: > 0 }
        ? ReleaseNotesFormatter.FormatBytes(_updateState.AvailableRelease.InstallerSizeBytes)
        : "Size unavailable";

    public string AvailableReleaseNotesText =>
        ReleaseNotesFormatter.FormatForDisplay(_updateState.AvailableRelease?.ReleaseNotes);

    public bool IsAvailableVersionSkipped => _updateState.IsSkippedAvailableVersion;
    public bool HasSkippedVersion => !string.IsNullOrWhiteSpace(_updateState.SkippedVersion);
    public string SkippedVersionDisplay => HasSkippedVersion ? $"Skipped v{_updateState.SkippedVersion}" : string.Empty;

    public double DownloadProgressPercent =>
        Math.Clamp((_updateState.DownloadProgress?.ProgressRatio ?? 0.0) * 100.0, 0.0, 100.0);

    public string DownloadPercentageText => $"{(int)Math.Round(DownloadProgressPercent)}%";

    public string DownloadBytesText
    {
        get
        {
            var prog = _updateState.DownloadProgress;
            if (prog == null) return string.Empty;
            var downloaded = ReleaseNotesFormatter.FormatBytes(prog.BytesDownloaded);
            return prog.TotalBytes is > 0
                ? $"{downloaded} / {ReleaseNotesFormatter.FormatBytes(prog.TotalBytes.Value)}"
                : downloaded;
        }
    }

    public string DownloadSpeedText =>
        ReleaseNotesFormatter.FormatSpeed(_updateState.DownloadProgress?.BytesPerSecond ?? 0.0);

    public string DownloadEtaText =>
        ReleaseNotesFormatter.FormatRemainingTime(_updateState.DownloadProgress?.EstimatedRemaining);

    public bool CanCheckForUpdates =>
        _updateService != null &&
        _updateState.Status != UpdateStatus.Checking &&
        _updateState.Status != UpdateStatus.Downloading &&
        _updateState.Status != UpdateStatus.Verifying &&
        _updateState.Status != UpdateStatus.InstallationInitiated;

    public bool ShowDownloadButton =>
        _updateState.AvailableRelease != null &&
        (_updateState.Status == UpdateStatus.UpdateAvailable || _updateState.Status == UpdateStatus.Failed);

    public bool ShowSkipButton =>
        _updateState.AvailableRelease != null &&
        !_updateState.IsSkippedAvailableVersion &&
        _updateState.Status != UpdateStatus.Downloading &&
        _updateState.Status != UpdateStatus.Verifying &&
        _updateState.Status != UpdateStatus.InstallationInitiated;

    public bool ShowInstallButton =>
        _updateState.AvailableRelease != null &&
        _updateState.Status == UpdateStatus.ReadyToInstall &&
        _updateState.IsDownloadedAndVerified;

    public bool ShowRetryButton =>
        _updateState.Status == UpdateStatus.Failed || _updateState.Status == UpdateStatus.Offline;

    public string VerificationChecksumDisplay
    {
        get
        {
            var v = _updateState.VerificationResult;
            if (v == null || !v.IsValid || string.IsNullOrEmpty(v.CalculatedSha256))
            {
                return string.Empty;
            }
            var shortHash = v.CalculatedSha256.Length >= 16
                ? $"{v.CalculatedSha256[..16]}..."
                : v.CalculatedSha256;
            return $"SHA-256 Verified ({shortHash})";
        }
    }

    public string AuthenticodeStatusNote
    {
        get
        {
            var v = _updateState.VerificationResult;
            if (v == null) return string.Empty;
            return v.SignatureStatus == AuthenticodeStatus.Valid
                ? "Publisher Authenticode signature verified."
                : "Integrity verified via SHA-256 against official GitHub release (Authenticode certificate not configured).";
        }
    }

    public bool IsInstallConfirmationOpen
    {
        get => _isInstallConfirmationOpen;
        set => SetProperty(ref _isInstallConfirmationOpen, value);
    }

    public ICommand CheckForUpdatesCommand { get; }
    public ICommand DownloadUpdateCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand SkipUpdateVersionCommand { get; }
    public ICommand ClearSkippedVersionCommand { get; }
    public ICommand RetryUpdateCommand { get; }
    public ICommand OpenInstallConfirmationCommand { get; }
    public ICommand CancelInstallConfirmationCommand { get; }
    public ICommand ConfirmInstallUpdateCommand { get; }

    public SettingsViewModel(
        IMLibraryManagerService libraryManager,
        ILogger<SettingsViewModel>? logger)
        : this(libraryManager, null, null, null, null, null, logger)
    {
    }

    public SettingsViewModel(
        IMLibraryManagerService libraryManager,
        IThemeManagerService? themeManager,
        ILogger<SettingsViewModel>? logger)
        : this(libraryManager, themeManager, null, null, null, null, logger)
    {
    }

    [ActivatorUtilitiesConstructor]
    public SettingsViewModel(
        IMLibraryManagerService libraryManager,
        IThemeManagerService? themeManager = null,
        MovieTime.Core.Library.ILibraryAutoSyncService? autoSyncService = null,
        IUpdateService? updateService = null,
        IUpdateApplicationLifecycle? updateLifecycle = null,
        IDispatcherService? dispatcher = null,
        ILogger<SettingsViewModel>? logger = null,
        IThemeSettingsService? themeSettingsService = null)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _themeManager = themeManager;
        _themeSettingsService = themeSettingsService ?? (themeManager as ThemeManagerService)?.SettingsService;
        _autoSyncService = autoSyncService;
        _updateService = updateService;
        _updateLifecycle = updateLifecycle;
        _dispatcher = dispatcher;
        _logger = logger ?? NullLogger<SettingsViewModel>.Instance;

        if (_themeSettingsService != null)
        {
            _playerHudAppearance = PlayerHudAppearanceHelper.Sanitize(_themeSettingsService.CurrentSettings.PlayerHudAppearance);
            _playerHudStyle = PlayerHudStyleHelper.Sanitize(_themeSettingsService.CurrentSettings.PlayerHudStyle);
            _playerHudSizePercent = PlayerHudSizeHelper.Sanitize(_themeSettingsService.CurrentSettings.PlayerHudSizePercent);
            _miniPlayerAlwaysOnTop = _themeSettingsService.CurrentSettings.MiniPlayerAlwaysOnTop;
            _themeSettingsService.SettingsChanged += OnThemeSettingsChanged;
        }

        if (_autoSyncService != null)
        {
            _autoSyncService.SyncCompleted += (s, e) =>
            {
                // A scan that changed no files leaves the library list unchanged; skip the
                // full settings-page reload so an idle background reconciliation causes no UI work.
                if (!e.HasLibraryChanges)
                {
                    return;
                }

                _ = LoadLibrariesAsync();
            };
        }

        LoadLibrariesCommand = new AsyncRelayCommand(LoadLibrariesAsync);
        OpenAddDialogCommand = new AsyncRelayCommand(OpenAddDialogAsync);
        CloseAddDialogCommand = new RelayCommand(CloseAddDialog);
        ConfirmAddLibraryCommand = new AsyncRelayCommand(ConfirmAddLibraryAsync);
        RemoveLibraryCommand = new AsyncRelayCommand<int>(RemoveLibraryAsync);
        ToggleLibraryEnabledCommand = new AsyncRelayCommand<RegisteredMLibraryViewModel>(ToggleLibraryEnabledAsync);
        ScanAllLibrariesCommand = new AsyncRelayCommand(ScanAllLibrariesAsync);
        ScanSingleLibraryCommand = new AsyncRelayCommand<int>(ScanSingleLibraryAsync);
        SelectGeneralTabCommand = new RelayCommand(() => SelectedTabIndex = 0);
        SelectThemeTabCommand = new RelayCommand(() => SelectedTabIndex = 1);
        SelectUpdatesTabCommand = new RelayCommand(() => SelectedTabIndex = 2);
        SelectPlayerTabCommand = new RelayCommand(() => SelectedTabIndex = 3);
        NavigateHomeCommand = new RelayCommand(() => NavigationRequested?.Invoke("Home"));
        NavigateMoviesCommand = new RelayCommand(() => NavigationRequested?.Invoke("Movies"));

        SetDayThemeCommand = new RelayCommand(() => _themeManager?.SetThemeValue(0.0));
        SetTwilightThemeCommand = new RelayCommand(() => _themeManager?.SetThemeValue(0.5));
        SetNightThemeCommand = new RelayCommand(() => _themeManager?.SetThemeValue(1.0));
        SetTintedHudCommand = new RelayCommand(() => _ = SetPlayerHudAppearanceAsync(PlayerHudAppearance.Tinted));
        SetTransparentHudCommand = new RelayCommand(() => _ = SetPlayerHudAppearanceAsync(PlayerHudAppearance.Transparent));
        SetClassicHudStyleCommand = new RelayCommand(() => _ = SetPlayerHudStyleAsync(PlayerHudStyle.Classic));
        SetMinimalHudStyleCommand = new RelayCommand(() => _ = SetPlayerHudStyleAsync(PlayerHudStyle.Minimal));

        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        DownloadUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync);
        CancelDownloadCommand = new RelayCommand(() =>
        {
            _autoOpenConfirmationAfterDownload = false;
            _updateService?.CancelDownload();
        });
        SkipUpdateVersionCommand = new AsyncRelayCommand(async () =>
        {
            if (_updateService != null) await _updateService.SkipAvailableVersionAsync();
        });
        ClearSkippedVersionCommand = new AsyncRelayCommand(async () =>
        {
            if (_updateService != null) await _updateService.ClearSkippedVersionAsync();
        });
        RetryUpdateCommand = new AsyncRelayCommand(RetryUpdateAsync);
        OpenInstallConfirmationCommand = new RelayCommand(() =>
        {
            if (ShowInstallButton)
            {
                IsInstallConfirmationOpen = true;
            }
        });
        CancelInstallConfirmationCommand = new RelayCommand(() => IsInstallConfirmationOpen = false);
        ConfirmInstallUpdateCommand = new AsyncRelayCommand(ConfirmInstallUpdateAsync);

        if (_themeManager != null)
        {
            _themeManager.ThemeChanged += (val, mode) =>
            {
                OnPropertyChanged(nameof(CurrentThemeValue));
                OnPropertyChanged(nameof(CurrentThemeMode));
                OnPropertyChanged(nameof(ThemeModeTitle));
                OnPropertyChanged(nameof(ThemeDescription));
                OnPropertyChanged(nameof(ThemePercentageInt));
                OnPropertyChanged(nameof(ThemePercentageText));
            };
        }

        if (_updateService != null)
        {
            _updateState = _updateService.CurrentState;
            _updateService.StateChanged += OnUpdateStateChanged;
        }
    }

    public async Task StartUpdateWorkflowFromNotificationAsync()
    {
        SelectedTabIndex = 2;

        if (_updateService == null)
        {
            return;
        }

        var state = _updateService.CurrentState;
        if (state.Status == UpdateStatus.ReadyToInstall && state.IsDownloadedAndVerified)
        {
            IsInstallConfirmationOpen = true;
            return;
        }

        if (state.AvailableRelease != null &&
            state.Status != UpdateStatus.Downloading &&
            state.Status != UpdateStatus.Verifying)
        {
            _autoOpenConfirmationAfterDownload = true;
            await _updateService.DownloadUpdateAsync();
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_updateService == null) return;
        await _updateService.CheckForUpdatesAsync(isManual: true);
    }

    private async Task DownloadUpdateAsync()
    {
        if (_updateService == null) return;
        _autoOpenConfirmationAfterDownload = false;
        await _updateService.DownloadUpdateAsync();
    }

    private async Task RetryUpdateAsync()
    {
        if (_updateService == null) return;
        var current = _updateService.CurrentState;
        if (current.AvailableRelease != null && !current.IsDownloadedAndVerified)
        {
            await _updateService.DownloadUpdateAsync();
        }
        else
        {
            await _updateService.CheckForUpdatesAsync(isManual: true);
        }
    }

    private async Task ConfirmInstallUpdateAsync()
    {
        IsInstallConfirmationOpen = false;
        if (_updateService == null) return;

        await _updateService.InstallVerifiedUpdateAsync(
            prepareForShutdownAsync: _updateLifecycle != null ? _updateLifecycle.PrepareForInstallerLaunchAsync : null,
            requestAppShutdown: _updateLifecycle != null ? _updateLifecycle.RequestGracefulShutdown : null);
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snapshot)
    {
        void Apply()
        {
            _updateState = snapshot;
            OnPropertyChanged(nameof(AutoCheckForUpdates));
            OnPropertyChanged(nameof(ReceiveTestUpdates));
            OnPropertyChanged(nameof(EffectiveUpdateChannel));
            OnPropertyChanged(nameof(PreferredTestChannel));
            OnPropertyChanged(nameof(IsPreReleaseChannelSelected));
            OnPropertyChanged(nameof(IsDeveloperBetaChannelSelected));
            OnPropertyChanged(nameof(ActiveChannelDisplayName));
            OnPropertyChanged(nameof(CurrentInstalledVersionText));
            OnPropertyChanged(nameof(LastUpdateCheckDisplay));
            OnPropertyChanged(nameof(UpdateStatus));
            OnPropertyChanged(nameof(UpdateStatusLabel));
            OnPropertyChanged(nameof(UpdateStatusDescription));
            OnPropertyChanged(nameof(IsUpdateStatusUpToDate));
            OnPropertyChanged(nameof(IsUpdateStatusAvailable));
            OnPropertyChanged(nameof(IsUpdateStatusChecking));
            OnPropertyChanged(nameof(IsUpdateStatusDownloading));
            OnPropertyChanged(nameof(IsUpdateStatusVerifying));
            OnPropertyChanged(nameof(IsUpdateStatusReadyToInstall));
            OnPropertyChanged(nameof(IsUpdateStatusInitiated));
            OnPropertyChanged(nameof(IsUpdateStatusFailed));
            OnPropertyChanged(nameof(IsUpdateStatusOffline));
            OnPropertyChanged(nameof(HasUpdateAvailableBadge));
            OnPropertyChanged(nameof(HasAvailableRelease));
            OnPropertyChanged(nameof(AvailableVersionText));
            OnPropertyChanged(nameof(AvailableReleaseDateText));
            OnPropertyChanged(nameof(AvailableInstallerSizeText));
            OnPropertyChanged(nameof(AvailableReleaseNotesText));
            OnPropertyChanged(nameof(IsAvailableVersionSkipped));
            OnPropertyChanged(nameof(HasSkippedVersion));
            OnPropertyChanged(nameof(SkippedVersionDisplay));
            OnPropertyChanged(nameof(DownloadProgressPercent));
            OnPropertyChanged(nameof(DownloadPercentageText));
            OnPropertyChanged(nameof(DownloadBytesText));
            OnPropertyChanged(nameof(DownloadSpeedText));
            OnPropertyChanged(nameof(DownloadEtaText));
            OnPropertyChanged(nameof(CanCheckForUpdates));
            OnPropertyChanged(nameof(ShowDownloadButton));
            OnPropertyChanged(nameof(ShowSkipButton));
            OnPropertyChanged(nameof(ShowInstallButton));
            OnPropertyChanged(nameof(ShowRetryButton));
            OnPropertyChanged(nameof(VerificationChecksumDisplay));
            OnPropertyChanged(nameof(AuthenticodeStatusNote));

            if (_autoOpenConfirmationAfterDownload)
            {
                if (snapshot.Status == UpdateStatus.ReadyToInstall && snapshot.IsDownloadedAndVerified)
                {
                    _autoOpenConfirmationAfterDownload = false;
                    IsInstallConfirmationOpen = true;
                }
                else if (snapshot.Status == UpdateStatus.Failed || snapshot.Status == UpdateStatus.UpdateAvailable)
                {
                    _autoOpenConfirmationAfterDownload = false;
                }
            }
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void OnThemeSettingsChanged(ThemeSettings settings)
    {
        SyncPlayerHudAppearanceOnUi(settings.PlayerHudAppearance);
        SyncPlayerHudStyleOnUi(settings.PlayerHudStyle);
        SyncPlayerHudSizeOnUi(settings.PlayerHudSizePercent);
        SyncMiniPlayerAlwaysOnTopOnUi(settings.MiniPlayerAlwaysOnTop);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_updateService != null)
        {
            _updateService.StateChanged -= OnUpdateStateChanged;
        }
        if (_themeSettingsService != null)
        {
            _themeSettingsService.SettingsChanged -= OnThemeSettingsChanged;
        }
    }

    public async Task InitializeAsync()
    {
        if (_themeSettingsService != null)
        {
            var settings = await _themeSettingsService.LoadSettingsAsync();
            SyncPlayerHudAppearanceOnUi(settings.PlayerHudAppearance);
            SyncPlayerHudStyleOnUi(settings.PlayerHudStyle);
            SyncPlayerHudSizeOnUi(settings.PlayerHudSizePercent);
            SyncMiniPlayerAlwaysOnTopOnUi(settings.MiniPlayerAlwaysOnTop);
        }

        await LoadLibrariesAsync();
    }

    public async Task LoadLibrariesAsync()
    {
        try
        {
            IsLoading = true;
            var libraries = await _libraryManager.GetRegisteredLibrariesAsync();

            RegisteredLibraries.Clear();
            foreach (var lib in libraries)
            {
                var vm = RegisteredMLibraryViewModel.FromModel(lib);
                vm.ScanCommand = new AsyncRelayCommand(async () => await ScanSingleLibraryAsync(vm.Id));
                vm.RemoveCommand = new AsyncRelayCommand(async () => await RemoveLibraryAsync(vm.Id));
                vm.ToggleEnabledCommand = new AsyncRelayCommand(async () => await ToggleLibraryEnabledAsync(vm));
                RegisteredLibraries.Add(vm);
            }

            OnPropertyChanged(nameof(IsLibraryEmpty));
            OnPropertyChanged(nameof(HasRegisteredLibraries));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load registered libraries.");
            StatusMessage = $"Error loading libraries: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task OpenAddDialogAsync()
    {
        try
        {
            ConfirmCreateFolder = false;
            AvailableDrives.Clear();

            var drives = _libraryManager.GetAvailableDrives();
            foreach (var drive in drives)
            {
                AvailableDrives.Add(drive);
            }

            SelectedDrive = AvailableDrives.FirstOrDefault(d => d.IsReady);
            await UpdateRegistrationPreviewAsync();

            IsAddDialogOpen = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize add drive dialog.");
            StatusMessage = $"Error listing drives: {ex.Message}";
        }
    }

    public void CloseAddDialog()
    {
        IsAddDialogOpen = false;
        ConfirmCreateFolder = false;
        CurrentPreview = null;
    }

    private async Task UpdateRegistrationPreviewAsync()
    {
        if (SelectedDrive == null)
        {
            CurrentPreview = null;
            return;
        }

        try
        {
            CurrentPreview = await _libraryManager.PreviewDriveRegistrationAsync(SelectedDrive.DriveLetter);
            ConfirmCreateFolder = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to preview registration for drive '{Drive}'.", SelectedDrive.DriveLetter);
            CurrentPreview = new MLibraryRegistrationPreview
            {
                DriveLetter = SelectedDrive.DriveLetter,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task ConfirmAddLibraryAsync()
    {
        if (SelectedDrive == null || CurrentPreview == null || !CanConfirmAdd)
        {
            return;
        }

        try
        {
            IsLoading = true;
            bool createFolder = ConfirmCreateFolder || !CurrentPreview.FolderAlreadyExists;
            var registered = await _libraryManager.RegisterDriveLibraryAsync(SelectedDrive.DriveLetter, createFolder);

            StatusMessage = $"Registered MLibrary on drive {registered.DriveLetter} ({registered.Path}).";
            CloseAddDialog();
            if (_autoSyncService != null)
            {
                await _autoSyncService.RefreshWatchersAsync();
            }
            await LoadLibrariesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register MLibrary on drive '{Drive}'.", SelectedDrive.DriveLetter);
            StatusMessage = $"Registration failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task RemoveLibraryAsync(int libraryId)
    {
        try
        {
            IsLoading = true;
            bool removed = await _libraryManager.RemoveLibraryAsync(libraryId);
            if (removed)
            {
                StatusMessage = "Library folder unhooked from River.";
                if (_autoSyncService != null)
                {
                    await _autoSyncService.RefreshWatchersAsync();
                }
                await LoadLibrariesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove library {Id}.", libraryId);
            StatusMessage = $"Failed to remove library: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task ToggleLibraryEnabledAsync(RegisteredMLibraryViewModel? library)
    {
        if (library == null) return;

        try
        {
            bool newEnabled = !library.IsEnabled;
            bool updated = await _libraryManager.SetLibraryEnabledAsync(library.Id, newEnabled);
            if (updated)
            {
                library.IsEnabled = newEnabled;
                if (_autoSyncService != null)
                {
                    await _autoSyncService.RefreshWatchersAsync();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to toggle enabled state for library {Id}.", library.Id);
            StatusMessage = $"Error updating library: {ex.Message}";
        }
    }

    public async Task ScanAllLibrariesAsync()
    {
        try
        {
            IsScanning = true;
            StatusMessage = "Scanning registered MLibrary folders...";

            var result = await _libraryManager.ScanLibrariesAsync();
            StatusMessage = $"Scan completed: {result.FilesDiscovered} files discovered ({result.MoviesClassified} movies, {result.TvEpisodesClassified} episodes), {result.FilesImported} imported, {result.FilesUpdated} updated.";

            await LoadLibrariesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed during full library scan.");
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    public async Task ScanSingleLibraryAsync(int libraryId)
    {
        try
        {
            IsScanning = true;
            StatusMessage = "Scanning selected library folder...";

            var result = await _libraryManager.ScanLibrariesAsync(new[] { libraryId });
            StatusMessage = $"Library scan completed: {result.FilesDiscovered} files discovered ({result.MoviesClassified} movies, {result.TvEpisodesClassified} episodes), {result.FilesImported} imported, {result.FilesUpdated} updated.";

            await LoadLibrariesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed scanning library {Id}.", libraryId);
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }
}
