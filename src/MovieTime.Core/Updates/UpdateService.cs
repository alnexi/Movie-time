using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Services;

namespace MovieTime.Core.Updates;

/// <summary>
/// Thread-safe singleton coordinator managing automatic background update checks,
/// manual checks, download lifecycle, cryptographic SHA-256 verification, and safe upgrade launch.
/// </summary>
public sealed class UpdateService : IUpdateService
{
    public static readonly TimeSpan DefaultStartupDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan SchedulerPollInterval = TimeSpan.FromMinutes(30);

    private readonly IUpdateSettingsService _settingsService;
    private readonly IGitHubReleaseClient _releaseClient;
    private readonly IInstallerDownloadService _downloadService;
    private readonly IInstallerVerifier _verifier;
    private readonly IInstallerLauncher _launcher;
    private readonly IAppEnvironment _appEnvironment;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _checkInterval;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger<UpdateService> _logger;

    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _schedulerCts;
    private Task? _schedulerTask;
    private CancellationTokenSource? _downloadCts;

    private UpdateStateSnapshot _state;
    private bool _notificationDismissedThisSession;
    private bool _disposed;

    public UpdateStateSnapshot CurrentState
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public event Action<UpdateStateSnapshot>? StateChanged;

    public UpdateService(
        IUpdateSettingsService settingsService,
        IGitHubReleaseClient releaseClient,
        IInstallerDownloadService downloadService,
        IInstallerVerifier verifier,
        IInstallerLauncher launcher,
        IAppEnvironment? appEnvironment = null,
        ILogger<UpdateService>? logger = null,
        TimeSpan? startupDelay = null,
        TimeSpan? checkInterval = null,
        TimeSpan? pollInterval = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _releaseClient = releaseClient ?? throw new ArgumentNullException(nameof(releaseClient));
        _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _appEnvironment = appEnvironment ?? new AppEnvironment();
        _logger = logger ?? NullLogger<UpdateService>.Instance;

        _startupDelay = startupDelay ?? DefaultStartupDelay;
        _checkInterval = checkInterval ?? DefaultCheckInterval;
        _pollInterval = pollInterval ?? SchedulerPollInterval;
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);

        // Ensure leftover partial downloads from abnormal exits are removed immediately
        _downloadService.CleanupPartialDownloads();

        var persisted = _settingsService.GetSettings();
        CleanupObsoleteCachedInstallers(persisted);

        _state = new UpdateStateSnapshot
        {
            CurrentVersion = _appEnvironment.ApplicationVersion,
            AutoCheckEnabled = persisted.AutoCheckEnabled,
            LastCheckedUtc = persisted.LastCheckedUtc,
            LastSuccessfulCheckUtc = persisted.LastSuccessfulCheckUtc,
            SkippedVersion = persisted.SkippedVersion,
            Status = UpdateStatus.UpToDate,
            StatusMessage = persisted.LastSuccessfulCheckUtc.HasValue
                ? "You're up to date."
                : "Automatic updates enabled."
        };
    }

    public void StartBackgroundScheduler()
    {
        lock (_stateLock)
        {
            if (_disposed || _schedulerCts != null)
            {
                return;
            }

            _schedulerCts = new CancellationTokenSource();
            var token = _schedulerCts.Token;
            _schedulerTask = Task.Run(() => RunSchedulerLoopAsync(token), CancellationToken.None);
        }

        _logger.LogInformation(
            "Background update scheduler armed (InitialDelay={DelaySec}s, IntervalHours={IntervalHours}h).",
            _startupDelay.TotalSeconds, _checkInterval.TotalHours);
    }

    private async Task RunSchedulerLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_startupDelay > TimeSpan.Zero)
            {
                await Task.Delay(_startupDelay, ct).ConfigureAwait(false);
            }

            await EvaluateStartupScheduleAsync(ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);

                var settings = _settingsService.GetSettings();
                if (!settings.AutoCheckEnabled)
                {
                    continue;
                }

                if (IsCheckDue(settings))
                {
                    await CheckForUpdatesAsync(isManual: false, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown cancellation
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background update scheduler stopped due to unexpected error.");
        }
    }

    private async Task EvaluateStartupScheduleAsync(CancellationToken ct)
    {
        var settings = _settingsService.GetSettings();

        if (!settings.AutoCheckEnabled)
        {
            _logger.LogDebug("Automatic background update check skipped because AutoCheckEnabled is false.");
            return;
        }

        if (IsCheckDue(settings))
        {
            await CheckForUpdatesAsync(isManual: false, ct).ConfigureAwait(false);
            return;
        }

        // Within 24h window: evaluate cached release data locally without redundant network traffic
        if (!string.IsNullOrWhiteSpace(settings.CachedReleasesJson))
        {
            var cachedLatest = GitHubReleaseParser.SelectLatestStableRelease(settings.CachedReleasesJson);
            if (cachedLatest != null)
            {
                ApplyReleaseEvaluation(cachedLatest, settings, isManual: false);
            }
        }
    }

    private bool IsCheckDue(UpdateSettings settings)
    {
        if (!settings.LastSuccessfulCheckUtc.HasValue)
        {
            return true;
        }

        var elapsed = _utcNow() - settings.LastSuccessfulCheckUtc.Value;
        return elapsed >= _checkInterval || elapsed < TimeSpan.Zero;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool isManual = false, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return new UpdateCheckResult { IsSuccess = false, ErrorMessage = "Updater has stopped." };
        }

        if (!await _checkGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Update check requested while another check is already in progress; coalescing.");
            var existing = CurrentState;
            return new UpdateCheckResult
            {
                IsSuccess = existing.Status != UpdateStatus.Failed && existing.Status != UpdateStatus.Offline,
                IsUpdateAvailable = existing.AvailableRelease != null,
                IsSkippedVersion = existing.IsSkippedAvailableVersion,
                Release = existing.AvailableRelease,
                ErrorMessage = existing.ErrorMessage
            };
        }

        try
        {
            var settings = _settingsService.GetSettings();
            var previousRelease = CurrentState.AvailableRelease;
            var previousStatus = CurrentState.Status;

            // Never clobber an active download / ready installer / launched state during background check
            if (previousStatus == UpdateStatus.Downloading ||
                previousStatus == UpdateStatus.Verifying ||
                previousStatus == UpdateStatus.InstallationInitiated)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = true,
                    IsUpdateAvailable = previousRelease != null,
                    Release = previousRelease
                };
            }

            if (isManual)
            {
                _notificationDismissedThisSession = false;
            }

            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = _appEnvironment.ApplicationVersion,
                Status = UpdateStatus.Checking,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = s.LastCheckedUtc,
                LastSuccessfulCheckUtc = s.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = s.AvailableRelease,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsNotificationVisible = s.IsNotificationVisible,
                IsDownloadedAndVerified = s.IsDownloadedAndVerified,
                DownloadedInstallerPath = s.DownloadedInstallerPath,
                VerificationResult = s.VerificationResult,
                DownloadProgress = s.DownloadProgress,
                StatusMessage = "Checking for updates...",
                ErrorMessage = null
            });

            var fetchResult = await _releaseClient.FetchReleasesAsync(
                settings.CachedETag,
                settings.CachedLastModified,
                cancellationToken).ConfigureAwait(false);

            var now = _utcNow();

            if (!fetchResult.IsSuccess)
            {
                await _settingsService.UpdateAsync(u => u.LastCheckedUtc = now, cancellationToken).ConfigureAwait(false);

                var status = fetchResult.IsOffline ? UpdateStatus.Offline : UpdateStatus.Failed;
                var msg = fetchResult.IsOffline
                    ? "Offline — unable to reach GitHub. River will retry automatically later."
                    : fetchResult.ErrorMessage ?? "Unable to check for updates right now.";

                UpdateSnapshot(s => new UpdateStateSnapshot
                {
                    CurrentVersion = _appEnvironment.ApplicationVersion,
                    Status = status,
                    AutoCheckEnabled = settings.AutoCheckEnabled,
                    LastCheckedUtc = now,
                    LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                    SkippedVersion = settings.SkippedVersion,
                    AvailableRelease = s.AvailableRelease,
                    IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                    IsNotificationVisible = false,
                    IsDownloadedAndVerified = s.IsDownloadedAndVerified,
                    DownloadedInstallerPath = s.DownloadedInstallerPath,
                    VerificationResult = s.VerificationResult,
                    DownloadProgress = null,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });

                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    IsOffline = fetchResult.IsOffline,
                    ErrorMessage = msg
                };
            }

            string? jsonToEvaluate = fetchResult.IsNotModified
                ? settings.CachedReleasesJson
                : fetchResult.RawJson;

            await _settingsService.UpdateAsync(u =>
            {
                u.LastCheckedUtc = now;
                u.LastSuccessfulCheckUtc = now;
                if (!string.IsNullOrWhiteSpace(fetchResult.ETag))
                {
                    u.CachedETag = fetchResult.ETag;
                }
                if (!string.IsNullOrWhiteSpace(fetchResult.LastModified))
                {
                    u.CachedLastModified = fetchResult.LastModified;
                }
                if (!fetchResult.IsNotModified && !string.IsNullOrWhiteSpace(fetchResult.RawJson))
                {
                    u.CachedReleasesJson = fetchResult.RawJson;
                }
            }, cancellationToken).ConfigureAwait(false);

            var refreshedSettings = _settingsService.GetSettings();

            if (string.IsNullOrWhiteSpace(jsonToEvaluate))
            {
                SetUpToDateState(refreshedSettings, "You are running the latest version of River.");
                return new UpdateCheckResult { IsSuccess = true, IsNotModified = fetchResult.IsNotModified };
            }

            var latestStable = GitHubReleaseParser.SelectLatestStableRelease(jsonToEvaluate);
            if (latestStable == null)
            {
                _logger.LogInformation("No published stable River release with valid installer asset was found.");
                SetUpToDateState(refreshedSettings, "You are running the latest stable version of River.");
                return new UpdateCheckResult { IsSuccess = true, IsNotModified = fetchResult.IsNotModified };
            }

            var evaluation = ApplyReleaseEvaluation(latestStable, refreshedSettings, isManual);
            return new UpdateCheckResult
            {
                IsSuccess = true,
                IsNotModified = fetchResult.IsNotModified,
                IsUpdateAvailable = evaluation.IsUpdateAvailable,
                IsSkippedVersion = evaluation.IsSkipped,
                Release = evaluation.IsUpdateAvailable ? latestStable : null
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var settings = _settingsService.GetSettings();
            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = _appEnvironment.ApplicationVersion,
                Status = s.AvailableRelease != null ? UpdateStatus.UpdateAvailable : UpdateStatus.UpToDate,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = s.AvailableRelease,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsNotificationVisible = s.IsNotificationVisible,
                IsDownloadedAndVerified = s.IsDownloadedAndVerified,
                DownloadedInstallerPath = s.DownloadedInstallerPath,
                VerificationResult = s.VerificationResult,
                StatusMessage = "Update check cancelled."
            });
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure while checking for updates.");
            var settings = _settingsService.GetSettings();
            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = _appEnvironment.ApplicationVersion,
                Status = UpdateStatus.Failed,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = s.AvailableRelease,
                StatusMessage = "Unable to check for updates right now.",
                ErrorMessage = "Unable to check for updates right now."
            });
            return new UpdateCheckResult
            {
                IsSuccess = false,
                ErrorMessage = "Unable to check for updates right now."
            };
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private (bool IsUpdateAvailable, bool IsSkipped) ApplyReleaseEvaluation(
        UpdateReleaseInfo candidate,
        UpdateSettings settings,
        bool isManual)
    {
        if (!SemanticVersion.TryParse(_appEnvironment.ApplicationVersion, out var installedVer) || installedVer == null)
        {
            _logger.LogWarning("Installed version '{Version}' could not be parsed; falling back safely to UpToDate.",
                _appEnvironment.ApplicationVersion);
            SetUpToDateState(settings, "You are running the latest version of River.");
            return (false, false);
        }

        if (candidate.Version <= installedVer)
        {
            _logger.LogDebug(
                "Installed version {Installed} is already up to date with latest stable release {Latest}.",
                installedVer, candidate.Version);
            CleanupObsoleteCachedInstallers(settings);
            SetUpToDateState(settings, $"You're up to date (River v{installedVer.NormalizedVersion}).");
            return (false, false);
        }

        bool isSkipped = !string.IsNullOrWhiteSpace(settings.SkippedVersion) &&
                         SemanticVersion.TryParse(settings.SkippedVersion, out var skippedVer) &&
                         skippedVer != null &&
                         candidate.Version == skippedVer;

        // Check if this release installer was already downloaded previously and still present on disk
        bool hasCachedDownload = !string.IsNullOrWhiteSpace(settings.DownloadedInstallerPath) &&
                                 File.Exists(settings.DownloadedInstallerPath) &&
                                 string.Equals(settings.DownloadedInstallerVersion, candidate.Version.NormalizedVersion, StringComparison.OrdinalIgnoreCase);

        string? downloadedPath = hasCachedDownload ? settings.DownloadedInstallerPath : null;
        UpdateStatus status = hasCachedDownload ? UpdateStatus.ReadyToInstall : UpdateStatus.UpdateAvailable;

        // Show notification if update is newer, NOT skipped, and NOT dismissed this session
        // (Manual check clears _notificationDismissedThisSession; however skipped versions never auto-pop the banner).
        bool showNotification = !isSkipped && !_notificationDismissedThisSession;

        string message = hasCachedDownload
            ? $"River v{candidate.Version.NormalizedVersion} is downloaded and ready to install."
            : isSkipped
                ? $"River v{candidate.Version.NormalizedVersion} is available (currently skipped)."
                : $"River v{candidate.Version.NormalizedVersion} is available.";

        UpdateSnapshot(_ => new UpdateStateSnapshot
        {
            CurrentVersion = _appEnvironment.ApplicationVersion,
            Status = status,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = candidate,
            IsSkippedAvailableVersion = isSkipped,
            IsNotificationVisible = showNotification,
            IsDownloadedAndVerified = hasCachedDownload,
            DownloadedInstallerPath = downloadedPath,
            StatusMessage = message,
            ErrorMessage = null
        });

        _logger.LogInformation(
            "Detected newer stable River release {NewVersion} (installed: {InstalledVersion}, skipped: {Skipped}, cached: {Cached}).",
            candidate.Version.NormalizedVersion, installedVer.NormalizedVersion, isSkipped, hasCachedDownload);

        return (true, isSkipped);
    }

    private void SetUpToDateState(UpdateSettings settings, string message)
    {
        UpdateSnapshot(_ => new UpdateStateSnapshot
        {
            CurrentVersion = _appEnvironment.ApplicationVersion,
            Status = UpdateStatus.UpToDate,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = null,
            IsSkippedAvailableVersion = false,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = false,
            DownloadedInstallerPath = null,
            VerificationResult = null,
            DownloadProgress = null,
            StatusMessage = message,
            ErrorMessage = null
        });
    }

    public async Task SetAutoCheckEnabledAsync(bool enabled)
    {
        await _settingsService.UpdateAsync(u => u.AutoCheckEnabled = enabled).ConfigureAwait(false);
        var settings = _settingsService.GetSettings();

        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = s.Status,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = s.AvailableRelease,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsNotificationVisible = s.IsNotificationVisible,
            IsDownloadedAndVerified = s.IsDownloadedAndVerified,
            DownloadedInstallerPath = s.DownloadedInstallerPath,
            VerificationResult = s.VerificationResult,
            DownloadProgress = s.DownloadProgress,
            StatusMessage = s.StatusMessage,
            ErrorMessage = s.ErrorMessage
        });

        _logger.LogInformation("Automatic update checking set to {Enabled}.", enabled);
    }

    public async Task SkipAvailableVersionAsync()
    {
        var available = CurrentState.AvailableRelease;
        if (available == null)
        {
            DismissNotification();
            return;
        }

        await _settingsService.UpdateAsync(u => u.SkippedVersion = available.Version.NormalizedVersion).ConfigureAwait(false);
        var settings = _settingsService.GetSettings();

        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = s.Status,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = s.AvailableRelease,
            IsSkippedAvailableVersion = true,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = s.IsDownloadedAndVerified,
            DownloadedInstallerPath = s.DownloadedInstallerPath,
            VerificationResult = s.VerificationResult,
            DownloadProgress = s.DownloadProgress,
            StatusMessage = $"River v{available.Version.NormalizedVersion} skipped.",
            ErrorMessage = null
        });

        _logger.LogInformation("User skipped River update v{Version}.", available.Version.NormalizedVersion);
    }

    public async Task ClearSkippedVersionAsync()
    {
        await _settingsService.UpdateAsync(u => u.SkippedVersion = null).ConfigureAwait(false);
        var settings = _settingsService.GetSettings();

        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = s.Status,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = null,
            AvailableRelease = s.AvailableRelease,
            IsSkippedAvailableVersion = false,
            IsNotificationVisible = s.AvailableRelease != null && !_notificationDismissedThisSession,
            IsDownloadedAndVerified = s.IsDownloadedAndVerified,
            DownloadedInstallerPath = s.DownloadedInstallerPath,
            VerificationResult = s.VerificationResult,
            DownloadProgress = s.DownloadProgress,
            StatusMessage = s.AvailableRelease != null
                ? $"River v{s.AvailableRelease.Version.NormalizedVersion} is available."
                : s.StatusMessage,
            ErrorMessage = null
        });
    }

    public void DismissNotification()
    {
        _notificationDismissedThisSession = true;
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = s.Status,
            AutoCheckEnabled = s.AutoCheckEnabled,
            LastCheckedUtc = s.LastCheckedUtc,
            LastSuccessfulCheckUtc = s.LastSuccessfulCheckUtc,
            SkippedVersion = s.SkippedVersion,
            AvailableRelease = s.AvailableRelease,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = s.IsDownloadedAndVerified,
            DownloadedInstallerPath = s.DownloadedInstallerPath,
            VerificationResult = s.VerificationResult,
            DownloadProgress = s.DownloadProgress,
            StatusMessage = s.StatusMessage,
            ErrorMessage = s.ErrorMessage
        });
    }

    public async Task DownloadUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        var targetRelease = CurrentState.AvailableRelease;
        if (targetRelease == null)
        {
            return;
        }

        if (!await _downloadGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Download requested while an update download is already active.");
            return;
        }

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            _downloadCts?.Dispose();
            _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _downloadCts;
        }

        try
        {
            var settings = _settingsService.GetSettings();

            // Check if a previously downloaded file for this exact version exists and verifies cleanly
            var existingCandidate = Path.Combine(
                _downloadService.UpdatesTempDirectory,
                $"River-Setup-x64-v{targetRelease.Version.NormalizedVersion}.exe");

            if (File.Exists(existingCandidate))
            {
                UpdateSnapshot(s => new UpdateStateSnapshot
                {
                    CurrentVersion = s.CurrentVersion,
                    Status = UpdateStatus.Verifying,
                    AutoCheckEnabled = settings.AutoCheckEnabled,
                    LastCheckedUtc = settings.LastCheckedUtc,
                    LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                    SkippedVersion = settings.SkippedVersion,
                    AvailableRelease = targetRelease,
                    IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                    IsNotificationVisible = false,
                    IsDownloadedAndVerified = false,
                    StatusMessage = "Verifying existing downloaded installer...",
                    ErrorMessage = null
                });

                var cachedVerify = await _verifier.VerifyInstallerAsync(existingCandidate, targetRelease, linkedCts.Token)
                    .ConfigureAwait(false);

                if (cachedVerify.IsValid)
                {
                    await PersistVerifiedDownloadAsync(targetRelease, existingCandidate, cachedVerify).ConfigureAwait(false);
                    return;
                }

                // Invalid cached installer was already deleted by verifier; proceed cleanly with fresh download
                await ClearPersistedDownloadAsync().ConfigureAwait(false);
            }

            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = s.CurrentVersion,
                Status = UpdateStatus.Downloading,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = targetRelease,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsNotificationVisible = false,
                IsDownloadedAndVerified = false,
                DownloadProgress = new UpdateDownloadProgress
                {
                    ProgressRatio = 0,
                    BytesDownloaded = 0,
                    TotalBytes = targetRelease.InstallerSizeBytes > 0 ? targetRelease.InstallerSizeBytes : null
                },
                StatusMessage = $"Downloading River v{targetRelease.Version.NormalizedVersion}...",
                ErrorMessage = null
            });

            var progressHandler = new Progress<UpdateDownloadProgress>(prog =>
            {
                UpdateSnapshot(s =>
                {
                    if (s.Status != UpdateStatus.Downloading) return s;
                    return new UpdateStateSnapshot
                    {
                        CurrentVersion = s.CurrentVersion,
                        Status = UpdateStatus.Downloading,
                        AutoCheckEnabled = s.AutoCheckEnabled,
                        LastCheckedUtc = s.LastCheckedUtc,
                        LastSuccessfulCheckUtc = s.LastSuccessfulCheckUtc,
                        SkippedVersion = s.SkippedVersion,
                        AvailableRelease = s.AvailableRelease,
                        IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                        IsNotificationVisible = false,
                        IsDownloadedAndVerified = false,
                        DownloadProgress = prog,
                        StatusMessage = $"Downloading River v{targetRelease.Version.NormalizedVersion} ({(int)Math.Round(prog.ProgressRatio * 100)}%)...",
                        ErrorMessage = null
                    };
                });
            });

            var downloadedPath = await _downloadService.DownloadInstallerAsync(targetRelease, progressHandler, linkedCts.Token)
                .ConfigureAwait(false);

            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = s.CurrentVersion,
                Status = UpdateStatus.Verifying,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = targetRelease,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsNotificationVisible = false,
                IsDownloadedAndVerified = false,
                StatusMessage = "Verifying installer SHA-256 checksum...",
                ErrorMessage = null
            });

            var verification = await _verifier.VerifyInstallerAsync(downloadedPath, targetRelease, linkedCts.Token)
                .ConfigureAwait(false);

            if (!verification.IsValid)
            {
                await ClearPersistedDownloadAsync().ConfigureAwait(false);
                var failMsg = verification.FailureReason ?? "Security verification failed. The downloaded file was removed.";

                UpdateSnapshot(s => new UpdateStateSnapshot
                {
                    CurrentVersion = s.CurrentVersion,
                    Status = UpdateStatus.Failed,
                    AutoCheckEnabled = settings.AutoCheckEnabled,
                    LastCheckedUtc = settings.LastCheckedUtc,
                    LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                    SkippedVersion = settings.SkippedVersion,
                    AvailableRelease = targetRelease,
                    IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                    IsNotificationVisible = false,
                    IsDownloadedAndVerified = false,
                    VerificationResult = verification,
                    StatusMessage = failMsg,
                    ErrorMessage = failMsg
                });
                return;
            }

            await PersistVerifiedDownloadAsync(targetRelease, downloadedPath, verification).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var settings = _settingsService.GetSettings();
            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = s.CurrentVersion,
                Status = UpdateStatus.UpdateAvailable,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = targetRelease,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsNotificationVisible = false,
                IsDownloadedAndVerified = false,
                DownloadProgress = null,
                StatusMessage = "Download cancelled. Ready whenever you want to try again.",
                ErrorMessage = null
            });
        }
        catch (UpdateSecurityException secEx)
        {
            await ClearPersistedDownloadAsync().ConfigureAwait(false);
            _logger.LogError(secEx, "Security policy blocked update download.");
            SetFailedDownloadState(targetRelease, secEx.Message);
        }
        catch (IOException ioEx)
        {
            _logger.LogWarning(ioEx, "I/O failure while downloading installer.");
            bool exposeDetail = ioEx.Message.Contains("disk space", StringComparison.OrdinalIgnoreCase) ||
                                ioEx.Message.StartsWith("Download incomplete:", StringComparison.OrdinalIgnoreCase);
            SetFailedDownloadState(targetRelease, exposeDetail
                ? ioEx.Message
                : "Download was interrupted or failed to save cleanly. You can retry when ready.");
        }
        catch (InvalidOperationException opEx) when (opEx.Message.StartsWith("Failed to download installer", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(opEx, "HTTP failure while downloading installer.");
            SetFailedDownloadState(targetRelease, opEx.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update download failed.");
            SetFailedDownloadState(targetRelease, "Failed to download the update. Please check your connection and try again.");
        }
        finally
        {
            lock (_stateLock)
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
            }
            _downloadGate.Release();
        }
    }

    public void CancelDownload()
    {
        lock (_stateLock)
        {
            _downloadCts?.Cancel();
        }
    }

    public async Task<InstallerLaunchResult> InstallVerifiedUpdateAsync(
        Func<Task>? prepareForShutdownAsync = null,
        Action? requestAppShutdown = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = CurrentState;
        var release = snapshot.AvailableRelease;
        var installerPath = snapshot.DownloadedInstallerPath;

        if (release == null || string.IsNullOrWhiteSpace(installerPath))
        {
            return new InstallerLaunchResult
            {
                Status = InstallerLaunchStatus.FileNotFound,
                ErrorMessage = "No downloaded update is available to install."
            };
        }

        // 1. Always re-verify SHA-256 and optional signature directly before launch (defense-in-depth)
        var settings = _settingsService.GetSettings();
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.Verifying,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = release,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsDownloadedAndVerified = false,
            DownloadedInstallerPath = installerPath,
            StatusMessage = "Re-verifying installer integrity before launching...",
            ErrorMessage = null
        });

        var verification = await _verifier.VerifyInstallerAsync(installerPath, release, cancellationToken)
            .ConfigureAwait(false);

        if (!verification.IsValid)
        {
            await ClearPersistedDownloadAsync().ConfigureAwait(false);
            var errMsg = verification.FailureReason ?? "Installer failed security verification and was deleted.";
            SetFailedDownloadState(release, errMsg);
            return new InstallerLaunchResult
            {
                Status = InstallerLaunchStatus.Failed,
                ErrorMessage = errMsg
            };
        }

        // 2. Save pending state, flush progress/settings, stop playback cleanly prior to launching installer
        if (prepareForShutdownAsync != null)
        {
            try
            {
                await prepareForShutdownAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error preparing application state prior to update launch; continuing safely.");
            }
        }

        // 3. Launch verified installer and let Windows handle UAC elevation prompt
        var launchResult = await _launcher.LaunchInstallerAsync(installerPath, cancellationToken)
            .ConfigureAwait(false);

        if (launchResult.Status == InstallerLaunchStatus.UacCancelled)
        {
            _logger.LogInformation("User declined Windows UAC elevation prompt; keeping River open with verified update preserved.");
            UpdateSnapshot(s => new UpdateStateSnapshot
            {
                CurrentVersion = s.CurrentVersion,
                Status = UpdateStatus.ReadyToInstall,
                AutoCheckEnabled = settings.AutoCheckEnabled,
                LastCheckedUtc = settings.LastCheckedUtc,
                LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                SkippedVersion = settings.SkippedVersion,
                AvailableRelease = release,
                IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
                IsDownloadedAndVerified = true,
                DownloadedInstallerPath = installerPath,
                VerificationResult = verification,
                StatusMessage = "Installation cancelled at Windows permission prompt. Verified installer is still ready.",
                ErrorMessage = null
            });
            return launchResult;
        }

        if (launchResult.Status != InstallerLaunchStatus.Launched)
        {
            var err = launchResult.ErrorMessage ?? "Could not start the River installer.";
            SetFailedDownloadState(release, err, keepDownloadedPath: File.Exists(installerPath) ? installerPath : null);
            return launchResult;
        }

        // 4. Installer launched -> transition to InstallationInitiated and close River cleanly
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.InstallationInitiated,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = release,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsDownloadedAndVerified = true,
            DownloadedInstallerPath = installerPath,
            VerificationResult = verification,
            StatusMessage = $"Installer started for v{release.Version.NormalizedVersion}. Closing River to apply update...",
            ErrorMessage = null
        });

        _logger.LogInformation("Verified installer launched for v{Version}. Initiating graceful River shutdown.",
            release.Version.NormalizedVersion);

        requestAppShutdown?.Invoke();
        return launchResult;
    }

    private async Task PersistVerifiedDownloadAsync(
        UpdateReleaseInfo release,
        string filePath,
        UpdateVerificationResult verification)
    {
        await _settingsService.UpdateAsync(u =>
        {
            u.DownloadedInstallerPath = filePath;
            u.DownloadedInstallerVersion = release.Version.NormalizedVersion;
            u.DownloadedInstallerSha256 = verification.CalculatedSha256;
        }).ConfigureAwait(false);

        var settings = _settingsService.GetSettings();
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.ReadyToInstall,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = release,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = true,
            DownloadedInstallerPath = filePath,
            VerificationResult = verification,
            DownloadProgress = new UpdateDownloadProgress
            {
                ProgressRatio = 1.0,
                BytesDownloaded = release.InstallerSizeBytes,
                TotalBytes = release.InstallerSizeBytes
            },
            StatusMessage = $"River v{release.Version.NormalizedVersion} verified and ready to install.",
            ErrorMessage = null
        });
    }

    private async Task ClearPersistedDownloadAsync()
    {
        await _settingsService.UpdateAsync(u =>
        {
            u.DownloadedInstallerPath = null;
            u.DownloadedInstallerVersion = null;
            u.DownloadedInstallerSha256 = null;
        }).ConfigureAwait(false);
    }

    private void SetFailedDownloadState(UpdateReleaseInfo release, string message, string? keepDownloadedPath = null)
    {
        var settings = _settingsService.GetSettings();
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.Failed,
            AutoCheckEnabled = settings.AutoCheckEnabled,
            LastCheckedUtc = settings.LastCheckedUtc,
            LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
            SkippedVersion = settings.SkippedVersion,
            AvailableRelease = release,
            IsSkippedAvailableVersion = s.IsSkippedAvailableVersion,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = !string.IsNullOrEmpty(keepDownloadedPath),
            DownloadedInstallerPath = keepDownloadedPath,
            DownloadProgress = null,
            StatusMessage = message,
            ErrorMessage = message
        });
    }

    private void CleanupObsoleteCachedInstallers(UpdateSettings settings)
    {
        try
        {
            if (SemanticVersion.TryParse(_appEnvironment.ApplicationVersion, out var currentVer) &&
                currentVer != null &&
                !string.IsNullOrWhiteSpace(settings.DownloadedInstallerVersion) &&
                SemanticVersion.TryParse(settings.DownloadedInstallerVersion, out var cachedVer) &&
                cachedVer != null &&
                cachedVer <= currentVer)
            {
                _downloadService.DeleteFileIfExists(settings.DownloadedInstallerPath);
                _ = ClearPersistedDownloadAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Non-fatal error cleaning up obsolete installer cache.");
        }
    }

    private void UpdateSnapshot(Func<UpdateStateSnapshot, UpdateStateSnapshot> transform)
    {
        UpdateStateSnapshot updated;
        lock (_stateLock)
        {
            updated = transform(_state);
            _state = updated;
        }

        StateChanged?.Invoke(updated);
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? schedCts;
        CancellationTokenSource? dlCts;
        Task? schedTask;

        lock (_stateLock)
        {
            schedCts = _schedulerCts;
            _schedulerCts = null;
            schedTask = _schedulerTask;
            _schedulerTask = null;
            dlCts = _downloadCts;
        }

        try
        {
            dlCts?.Cancel();
            schedCts?.Cancel();

            if (schedTask != null)
            {
                await schedTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore shutdown timeout or cancellation exceptions
        }
        finally
        {
            schedCts?.Dispose();
            _downloadService.CleanupPartialDownloads();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _schedulerCts?.Cancel();
            _downloadCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors during dispose
        }

        _schedulerCts?.Dispose();
        _schedulerCts = null;
        _downloadCts?.Dispose();
        _downloadCts = null;
        _checkGate.Dispose();
        _downloadGate.Dispose();
        _downloadService.CleanupPartialDownloads();
    }
}
