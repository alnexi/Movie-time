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
    private readonly SemaphoreSlim _channelGate = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _schedulerCts;
    private Task? _schedulerTask;
    private CancellationTokenSource? _downloadCts;
    private TaskCompletionSource? _downloadCompletedTcs;

    private UpdateStateSnapshot _state;
    private bool _receiveTestUpdates;
    private UpdateChannel _preferredTestChannel = UpdateChannel.PreRelease;
    private UpdateChannel _activeChannel = UpdateChannel.Stable;
    private long _channelEpoch;
    private bool _isInstallInProgress;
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
        _receiveTestUpdates = persisted.ReceiveTestUpdates;
        _preferredTestChannel = persisted.PreferredTestChannel;
        _activeChannel = persisted.EffectiveChannel;
        CleanupObsoleteCachedInstallers(persisted);

        _state = new UpdateStateSnapshot
        {
            CurrentVersion = _appEnvironment.ApplicationVersion,
            AutoCheckEnabled = persisted.AutoCheckEnabled,
            ReceiveTestUpdates = _receiveTestUpdates,
            PreferredTestChannel = _preferredTestChannel,
            ActiveChannel = _activeChannel,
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
            long evalEpoch;
            UpdateChannel evalChannel;
            lock (_stateLock)
            {
                if (_channelEpoch == 0 && settings.EffectiveChannel != _activeChannel)
                {
                    _receiveTestUpdates = settings.ReceiveTestUpdates;
                    _preferredTestChannel = settings.PreferredTestChannel;
                    _activeChannel = settings.EffectiveChannel;
                }
                evalEpoch = _channelEpoch;
                evalChannel = _activeChannel;
            }

            var cachedLatest = GitHubReleaseParser.SelectLatestReleaseForChannel(
                settings.CachedReleasesJson,
                evalChannel);
            if (cachedLatest != null)
            {
                TryCommitReleaseEvaluation(cachedLatest, settings, isManual: false, evalEpoch);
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
            long epochBeforeRead;
            lock (_stateLock)
            {
                epochBeforeRead = _channelEpoch;
            }

            var settings = _settingsService.GetSettings();
            lock (_stateLock)
            {
                // Synchronize only if an external caller modified persisted settings directly without SetUpdateChannelAsync.
                if (_channelEpoch == epochBeforeRead && settings.EffectiveChannel != _activeChannel)
                {
                    _receiveTestUpdates = settings.ReceiveTestUpdates;
                    _preferredTestChannel = settings.PreferredTestChannel;
                    _activeChannel = settings.EffectiveChannel;
                }
            }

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
                AvailableRelease = FilterCompatibleRelease(s.AvailableRelease, _activeChannel),
                IsSkippedAvailableVersion = FilterCompatibleRelease(s.AvailableRelease, _activeChannel) != null && s.IsSkippedAvailableVersion,
                IsNotificationVisible = FilterCompatibleRelease(s.AvailableRelease, _activeChannel) != null && s.IsNotificationVisible,
                IsDownloadedAndVerified = FilterCompatibleRelease(s.AvailableRelease, _activeChannel) != null && s.IsDownloadedAndVerified,
                DownloadedInstallerPath = FilterCompatibleRelease(s.AvailableRelease, _activeChannel) != null ? s.DownloadedInstallerPath : null,
                VerificationResult = FilterCompatibleRelease(s.AvailableRelease, _activeChannel) != null ? s.VerificationResult : null,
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
                var latestSettings = _settingsService.GetSettings();

                var status = fetchResult.IsOffline ? UpdateStatus.Offline : UpdateStatus.Failed;
                var msg = fetchResult.IsOffline
                    ? "Offline — unable to reach GitHub. River will retry automatically later."
                    : fetchResult.ErrorMessage ?? "Unable to check for updates right now.";

                UpdateSnapshot(s =>
                {
                    var compatibleRelease = FilterCompatibleRelease(s.AvailableRelease, _activeChannel);
                    return new UpdateStateSnapshot
                    {
                        CurrentVersion = _appEnvironment.ApplicationVersion,
                        Status = status,
                        AutoCheckEnabled = latestSettings.AutoCheckEnabled,
                        LastCheckedUtc = now,
                        LastSuccessfulCheckUtc = latestSettings.LastSuccessfulCheckUtc,
                        SkippedVersion = latestSettings.SkippedVersion,
                        AvailableRelease = compatibleRelease,
                        IsSkippedAvailableVersion = compatibleRelease != null && s.IsSkippedAvailableVersion,
                        IsNotificationVisible = false,
                        IsDownloadedAndVerified = compatibleRelease != null && s.IsDownloadedAndVerified,
                        DownloadedInstallerPath = compatibleRelease != null ? s.DownloadedInstallerPath : null,
                        VerificationResult = compatibleRelease != null ? s.VerificationResult : null,
                        DownloadProgress = null,
                        StatusMessage = msg,
                        ErrorMessage = msg
                    };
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

            // Re-evaluate atomically against _channelEpoch so a concurrent SetUpdateChannelAsync cannot be overwritten.
            while (true)
            {
                long evalEpoch;
                UpdateChannel evalChannel;
                lock (_stateLock)
                {
                    evalEpoch = _channelEpoch;
                    evalChannel = _activeChannel;
                }

                var refreshedSettings = _settingsService.GetSettings();
                lock (_stateLock)
                {
                    if (_channelEpoch == evalEpoch && refreshedSettings.EffectiveChannel != _activeChannel)
                    {
                        _receiveTestUpdates = refreshedSettings.ReceiveTestUpdates;
                        _preferredTestChannel = refreshedSettings.PreferredTestChannel;
                        _activeChannel = refreshedSettings.EffectiveChannel;
                    }
                    evalChannel = _activeChannel;
                }

                var preCommitState = CurrentState;
                if (preCommitState.Status == UpdateStatus.Downloading ||
                    preCommitState.Status == UpdateStatus.Verifying ||
                    preCommitState.Status == UpdateStatus.InstallationInitiated)
                {
                    return new UpdateCheckResult
                    {
                        IsSuccess = true,
                        IsNotModified = fetchResult.IsNotModified,
                        IsUpdateAvailable = preCommitState.AvailableRelease != null,
                        Release = preCommitState.AvailableRelease
                    };
                }

                if (string.IsNullOrWhiteSpace(jsonToEvaluate))
                {
                    if (TryCommitUpToDate(refreshedSettings, "You are running the latest version of River.", evalEpoch))
                    {
                        return new UpdateCheckResult { IsSuccess = true, IsNotModified = fetchResult.IsNotModified };
                    }
                    continue;
                }

                var latestEligible = GitHubReleaseParser.SelectLatestReleaseForChannel(jsonToEvaluate, evalChannel);
                if (latestEligible == null)
                {
                    var channelLabel = evalChannel == UpdateChannel.Stable
                        ? "stable"
                        : UpdateChannelClassifier.GetDisplayName(evalChannel);
                    _logger.LogInformation("No published {Channel} River release with valid installer asset was found.", channelLabel);

                    if (TryCommitUpToDate(refreshedSettings, $"You are running the latest {channelLabel} version of River.", evalEpoch))
                    {
                        return new UpdateCheckResult { IsSuccess = true, IsNotModified = fetchResult.IsNotModified };
                    }
                    continue;
                }

                var evaluation = TryCommitReleaseEvaluation(latestEligible, refreshedSettings, isManual, evalEpoch);
                if (!evaluation.Committed)
                {
                    continue;
                }

                return new UpdateCheckResult
                {
                    IsSuccess = true,
                    IsNotModified = fetchResult.IsNotModified,
                    IsUpdateAvailable = evaluation.IsUpdateAvailable,
                    IsSkippedVersion = evaluation.IsSkipped,
                    Release = evaluation.IsUpdateAvailable ? latestEligible : null
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var settings = _settingsService.GetSettings();
            UpdateSnapshot(s =>
            {
                var compatibleRelease = FilterCompatibleRelease(s.AvailableRelease, _activeChannel);
                return new UpdateStateSnapshot
                {
                    CurrentVersion = _appEnvironment.ApplicationVersion,
                    Status = compatibleRelease != null ? UpdateStatus.UpdateAvailable : UpdateStatus.UpToDate,
                    AutoCheckEnabled = settings.AutoCheckEnabled,
                    LastCheckedUtc = settings.LastCheckedUtc,
                    LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                    SkippedVersion = settings.SkippedVersion,
                    AvailableRelease = compatibleRelease,
                    IsSkippedAvailableVersion = compatibleRelease != null && s.IsSkippedAvailableVersion,
                    IsNotificationVisible = compatibleRelease != null && s.IsNotificationVisible,
                    IsDownloadedAndVerified = compatibleRelease != null && s.IsDownloadedAndVerified,
                    DownloadedInstallerPath = compatibleRelease != null ? s.DownloadedInstallerPath : null,
                    VerificationResult = compatibleRelease != null ? s.VerificationResult : null,
                    StatusMessage = "Update check cancelled."
                };
            });
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure while checking for updates.");
            var settings = _settingsService.GetSettings();
            UpdateSnapshot(s =>
            {
                var compatibleRelease = FilterCompatibleRelease(s.AvailableRelease, _activeChannel);
                return new UpdateStateSnapshot
                {
                    CurrentVersion = _appEnvironment.ApplicationVersion,
                    Status = UpdateStatus.Failed,
                    AutoCheckEnabled = settings.AutoCheckEnabled,
                    LastCheckedUtc = settings.LastCheckedUtc,
                    LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                    SkippedVersion = settings.SkippedVersion,
                    AvailableRelease = compatibleRelease,
                    IsSkippedAvailableVersion = compatibleRelease != null && s.IsSkippedAvailableVersion,
                    IsDownloadedAndVerified = compatibleRelease != null && s.IsDownloadedAndVerified,
                    DownloadedInstallerPath = compatibleRelease != null ? s.DownloadedInstallerPath : null,
                    VerificationResult = compatibleRelease != null ? s.VerificationResult : null,
                    StatusMessage = "Unable to check for updates right now.",
                    ErrorMessage = "Unable to check for updates right now."
                };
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

    private static UpdateReleaseInfo? FilterCompatibleRelease(UpdateReleaseInfo? release, UpdateChannel activeChannel)
    {
        if (release == null)
        {
            return null;
        }

        return UpdateChannelClassifier.IsEligibleForChannel(release.ChannelClassification, activeChannel)
            ? release
            : null;
    }

    private (bool Committed, bool IsUpdateAvailable, bool IsSkipped) TryCommitReleaseEvaluation(
        UpdateReleaseInfo candidate,
        UpdateSettings settings,
        bool isManual,
        long expectedEpoch)
    {
        if (!SemanticVersion.TryParse(_appEnvironment.ApplicationVersion, out var installedVer) || installedVer == null)
        {
            _logger.LogWarning("Installed version '{Version}' could not be parsed; falling back safely to UpToDate.",
                _appEnvironment.ApplicationVersion);
            bool committedFallback = TryCommitUpToDate(settings, "You are running the latest version of River.", expectedEpoch);
            return (committedFallback, false, false);
        }

        if (candidate.Version <= installedVer)
        {
            _logger.LogDebug(
                "Installed version {Installed} is already up to date with latest {Channel} release {Latest}.",
                installedVer, settings.EffectiveChannel, candidate.Version);
            if (!TryCommitUpToDate(settings, $"You're up to date (River v{installedVer.NormalizedVersion}).", expectedEpoch))
            {
                return (false, false, false);
            }
            CleanupObsoleteCachedInstallers(settings);
            return (true, false, false);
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

        UpdateStateSnapshot? published = null;
        lock (_stateLock)
        {
            if (_channelEpoch != expectedEpoch ||
                _isInstallInProgress ||
                _state.Status is UpdateStatus.Downloading or UpdateStatus.Verifying or UpdateStatus.InstallationInitiated)
            {
                return (false, false, false);
            }

            if (!UpdateChannelClassifier.IsEligibleForChannel(candidate.ChannelClassification, _activeChannel))
            {
                return (false, false, false);
            }

            var preservedVerification = hasCachedDownload &&
                                        _state.AvailableRelease?.Version == candidate.Version
                ? _state.VerificationResult
                : null;

            published = ApplyInMemoryChannelState(new UpdateStateSnapshot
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
                VerificationResult = preservedVerification,
                StatusMessage = message,
                ErrorMessage = null
            });
            _state = published;
        }

        StateChanged?.Invoke(published);

        _logger.LogInformation(
            "Detected newer {Channel} River release {NewVersion} (installed: {InstalledVersion}, skipped: {Skipped}, cached: {Cached}).",
            candidate.ChannelClassification, candidate.Version.NormalizedVersion, installedVer.NormalizedVersion, isSkipped, hasCachedDownload);

        return (true, true, isSkipped);
    }

    private bool TryCommitUpToDate(UpdateSettings settings, string message, long expectedEpoch)
    {
        UpdateStateSnapshot published;
        lock (_stateLock)
        {
            if (_channelEpoch != expectedEpoch ||
                _isInstallInProgress ||
                _state.Status is UpdateStatus.Downloading or UpdateStatus.Verifying or UpdateStatus.InstallationInitiated)
            {
                return false;
            }

            published = ApplyInMemoryChannelState(new UpdateStateSnapshot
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
            _state = published;
        }

        StateChanged?.Invoke(published);
        return true;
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

    public async Task SetUpdateChannelAsync(bool receiveTestUpdates, UpdateChannel? preferredTestChannel = null)
    {
        if (_disposed)
        {
            return;
        }

        await _channelGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await _settingsService.UpdateAsync(u =>
            {
                u.ReceiveTestUpdates = receiveTestUpdates;
                if (preferredTestChannel.HasValue && UpdateChannelClassifier.IsValidTestChannel(preferredTestChannel.Value))
                {
                    u.PreferredTestChannel = preferredTestChannel.Value;
                }
                else
                {
                    u.PreferredTestChannel = UpdateChannelClassifier.SanitizePreferredTestChannel(u.PreferredTestChannel);
                }
            }).ConfigureAwait(false);

            var settings = _settingsService.GetSettings();
            var newChannel = settings.EffectiveChannel;

            CancellationTokenSource? downloadToCancel = null;
            Task? downloadCompletionToAwait = null;
            UpdateStateSnapshot previousSnapshot;
            UpdateStateSnapshot? immediateSnapshot = null;
            long evalEpoch;

            lock (_stateLock)
            {
                _receiveTestUpdates = settings.ReceiveTestUpdates;
                _preferredTestChannel = settings.PreferredTestChannel;
                _activeChannel = newChannel;
                unchecked { _channelEpoch++; }
                evalEpoch = _channelEpoch;

                previousSnapshot = _state;
                bool hasIncompatibleCandidate = previousSnapshot.AvailableRelease != null &&
                    !UpdateChannelClassifier.IsEligibleForChannel(
                        previousSnapshot.AvailableRelease.ChannelClassification,
                        newChannel);

                if (_isInstallInProgress || previousSnapshot.Status == UpdateStatus.InstallationInitiated)
                {
                    // Never interrupt an active install verification, UAC elevation prompt, or launched installer.
                    _state = ApplyInMemoryChannelState(previousSnapshot);
                    immediateSnapshot = _state;
                }
                else if (previousSnapshot.Status == UpdateStatus.Checking)
                {
                    // Preserve Checking status; CheckForUpdatesAsync observes incremented _channelEpoch cleanly.
                    var compatibleRelease = hasIncompatibleCandidate ? null : previousSnapshot.AvailableRelease;
                    _state = ApplyInMemoryChannelState(new UpdateStateSnapshot
                    {
                        CurrentVersion = previousSnapshot.CurrentVersion,
                        Status = UpdateStatus.Checking,
                        AutoCheckEnabled = settings.AutoCheckEnabled,
                        LastCheckedUtc = settings.LastCheckedUtc,
                        LastSuccessfulCheckUtc = settings.LastSuccessfulCheckUtc,
                        SkippedVersion = settings.SkippedVersion,
                        AvailableRelease = compatibleRelease,
                        IsSkippedAvailableVersion = compatibleRelease != null && previousSnapshot.IsSkippedAvailableVersion,
                        IsNotificationVisible = compatibleRelease != null && previousSnapshot.IsNotificationVisible,
                        IsDownloadedAndVerified = compatibleRelease != null && previousSnapshot.IsDownloadedAndVerified,
                        DownloadedInstallerPath = compatibleRelease != null ? previousSnapshot.DownloadedInstallerPath : null,
                        VerificationResult = compatibleRelease != null ? previousSnapshot.VerificationResult : null,
                        DownloadProgress = previousSnapshot.DownloadProgress,
                        StatusMessage = previousSnapshot.StatusMessage,
                        ErrorMessage = previousSnapshot.ErrorMessage
                    });
                    immediateSnapshot = _state;
                }
                else if (previousSnapshot.Status is UpdateStatus.Downloading or UpdateStatus.Verifying)
                {
                    if (hasIncompatibleCandidate)
                    {
                        downloadToCancel = _downloadCts;
                        downloadCompletionToAwait = _downloadCompletedTcs?.Task;
                    }
                    else
                    {
                        _state = ApplyInMemoryChannelState(previousSnapshot);
                        immediateSnapshot = _state;
                    }
                }
            }

            if (immediateSnapshot != null)
            {
                StateChanged?.Invoke(immediateSnapshot);

                bool activeBinaryInUse;
                lock (_stateLock)
                {
                    activeBinaryInUse = _isInstallInProgress ||
                                        _state.Status is UpdateStatus.InstallationInitiated or UpdateStatus.Downloading or UpdateStatus.Verifying;
                }

                if (!activeBinaryInUse)
                {
                    await CleanupIncompatiblePersistedDownloadAsync(newChannel).ConfigureAwait(false);
                }

                _logger.LogInformation(
                    "Update channel updated during active operation: ReceiveTestUpdates={ReceiveTestUpdates}, PreferredTestChannel={PreferredTestChannel}, ActiveChannel={ActiveChannel}, Status={Status}.",
                    settings.ReceiveTestUpdates, settings.PreferredTestChannel, newChannel, immediateSnapshot.Status);
                return;
            }

            if (downloadToCancel != null)
            {
                try
                {
                    downloadToCancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Download completed right as cancellation was requested.
                }
            }

            if (downloadCompletionToAwait != null)
            {
                try
                {
                    await downloadCompletionToAwait.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                    // Unwinding cancellation/timeout handled defensively below.
                }
            }

            await CleanupIncompatiblePersistedDownloadAsync(newChannel, previousSnapshot.AvailableRelease)
                .ConfigureAwait(false);

            var refreshedSettings = _settingsService.GetSettings();
            if (!string.IsNullOrWhiteSpace(refreshedSettings.CachedReleasesJson))
            {
                var cachedLatest = GitHubReleaseParser.SelectLatestReleaseForChannel(refreshedSettings.CachedReleasesJson, newChannel);
                if (cachedLatest != null)
                {
                    TryCommitReleaseEvaluation(cachedLatest, refreshedSettings, isManual: false, evalEpoch);
                }
                else if (previousSnapshot.AvailableRelease != null || previousSnapshot.IsNotificationVisible || downloadCompletionToAwait != null)
                {
                    TryCommitUpToDate(refreshedSettings, $"You're up to date ({UpdateChannelClassifier.GetDisplayName(newChannel)} channel).", evalEpoch);
                }
                else
                {
                    UpdateSnapshot(s => s);
                }
            }
            else if (downloadCompletionToAwait != null ||
                     (previousSnapshot.AvailableRelease != null &&
                      !UpdateChannelClassifier.IsEligibleForChannel(previousSnapshot.AvailableRelease.ChannelClassification, newChannel)))
            {
                TryCommitUpToDate(refreshedSettings, $"You're up to date ({UpdateChannelClassifier.GetDisplayName(newChannel)} channel).", evalEpoch);
            }
            else
            {
                UpdateSnapshot(s => s);
            }

            _logger.LogInformation(
                "Update channel updated: ReceiveTestUpdates={ReceiveTestUpdates}, PreferredTestChannel={PreferredTestChannel}, ActiveChannel={ActiveChannel}.",
                settings.ReceiveTestUpdates, settings.PreferredTestChannel, newChannel);
        }
        finally
        {
            _channelGate.Release();
        }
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
        TaskCompletionSource completedTcs;
        lock (_stateLock)
        {
            if (!UpdateChannelClassifier.IsEligibleForChannel(targetRelease.ChannelClassification, _activeChannel))
            {
                _downloadGate.Release();
                return;
            }

            _downloadCts?.Dispose();
            _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _downloadCts;
            completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _downloadCompletedTcs = completedTcs;
        }

        try
        {
            await ExecuteDownloadCoreAsync(targetRelease, linkedCts).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_downloadCompletedTcs, completedTcs))
                {
                    _downloadCompletedTcs = null;
                }
                _downloadCts?.Dispose();
                _downloadCts = null;
            }
            completedTcs.TrySetResult();
            _downloadGate.Release();
        }
    }

    private async Task ExecuteDownloadCoreAsync(UpdateReleaseInfo targetRelease, CancellationTokenSource linkedCts)
    {
        var candidateFileName = $"River-Setup-x64-v{targetRelease.Version.NormalizedVersion}.exe";
        var existingCandidate = Path.Combine(_downloadService.UpdatesTempDirectory, candidateFileName);

        try
        {
            var settings = _settingsService.GetSettings();

            // Check if a previously downloaded file for this exact version exists and verifies cleanly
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

                if (!IsReleaseStillCompatibleWithActiveChannel(targetRelease))
                {
                    await DiscardIncompatibleDownloadAsync(existingCandidate).ConfigureAwait(false);
                    return;
                }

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

            if (!IsReleaseStillCompatibleWithActiveChannel(targetRelease))
            {
                await DiscardIncompatibleDownloadAsync(downloadedPath).ConfigureAwait(false);
                return;
            }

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

            if (!IsReleaseStillCompatibleWithActiveChannel(targetRelease))
            {
                await DiscardIncompatibleDownloadAsync(downloadedPath).ConfigureAwait(false);
                return;
            }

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
            if (!IsReleaseStillCompatibleWithActiveChannel(targetRelease))
            {
                await DiscardIncompatibleDownloadAsync(existingCandidate).ConfigureAwait(false);
                return;
            }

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
            SetFailedDownloadState(IsReleaseStillCompatibleWithActiveChannel(targetRelease) ? targetRelease : null, secEx.Message);
        }
        catch (IOException ioEx)
        {
            _logger.LogWarning(ioEx, "I/O failure while downloading installer.");
            bool exposeDetail = ioEx.Message.Contains("disk space", StringComparison.OrdinalIgnoreCase) ||
                                ioEx.Message.StartsWith("Download incomplete:", StringComparison.OrdinalIgnoreCase);
            SetFailedDownloadState(
                IsReleaseStillCompatibleWithActiveChannel(targetRelease) ? targetRelease : null,
                exposeDetail
                    ? ioEx.Message
                    : "Download was interrupted or failed to save cleanly. You can retry when ready.");
        }
        catch (InvalidOperationException opEx) when (opEx.Message.StartsWith("Failed to download installer", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(opEx, "HTTP failure while downloading installer.");
            SetFailedDownloadState(IsReleaseStillCompatibleWithActiveChannel(targetRelease) ? targetRelease : null, opEx.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update download failed.");
            SetFailedDownloadState(
                IsReleaseStillCompatibleWithActiveChannel(targetRelease) ? targetRelease : null,
                "Failed to download the update. Please check your connection and try again.");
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
        UpdateReleaseInfo? release;
        string? installerPath;
        lock (_stateLock)
        {
            release = _state.AvailableRelease;
            installerPath = _state.DownloadedInstallerPath;

            if (release == null || string.IsNullOrWhiteSpace(installerPath))
            {
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.FileNotFound,
                    ErrorMessage = "No downloaded update is available to install."
                };
            }

            if (!UpdateChannelClassifier.IsEligibleForChannel(release.ChannelClassification, _activeChannel))
            {
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.Failed,
                    ErrorMessage = "This installer belongs to a different update channel and is no longer selected."
                };
            }

            _isInstallInProgress = true;
        }

        try
        {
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
                if (!IsReleaseStillCompatibleWithActiveChannel(release))
                {
                    lock (_stateLock)
                    {
                        _isInstallInProgress = false;
                    }
                    await CleanupIncompatiblePersistedDownloadAsync(CurrentState.ActiveChannel, release).ConfigureAwait(false);
                    var postUacSettings = _settingsService.GetSettings();
                    UpdateSnapshot(s => new UpdateStateSnapshot
                    {
                        CurrentVersion = s.CurrentVersion,
                        Status = UpdateStatus.UpToDate,
                        AutoCheckEnabled = postUacSettings.AutoCheckEnabled,
                        LastCheckedUtc = postUacSettings.LastCheckedUtc,
                        LastSuccessfulCheckUtc = postUacSettings.LastSuccessfulCheckUtc,
                        SkippedVersion = postUacSettings.SkippedVersion,
                        AvailableRelease = null,
                        IsSkippedAvailableVersion = false,
                        IsNotificationVisible = false,
                        IsDownloadedAndVerified = false,
                        DownloadedInstallerPath = null,
                        VerificationResult = null,
                        DownloadProgress = null,
                        StatusMessage = $"You're up to date ({UpdateChannelClassifier.GetDisplayName(_activeChannel)} channel).",
                        ErrorMessage = null
                    });
                    return launchResult;
                }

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
        finally
        {
            lock (_stateLock)
            {
                _isInstallInProgress = false;
            }
        }
    }

    private async Task PersistVerifiedDownloadAsync(
        UpdateReleaseInfo release,
        string filePath,
        UpdateVerificationResult verification)
    {
        if (!IsReleaseStillCompatibleWithActiveChannel(release))
        {
            await DiscardIncompatibleDownloadAsync(filePath).ConfigureAwait(false);
            return;
        }

        await _settingsService.UpdateAsync(u =>
        {
            u.DownloadedInstallerPath = filePath;
            u.DownloadedInstallerVersion = release.Version.NormalizedVersion;
            u.DownloadedInstallerSha256 = verification.CalculatedSha256;
        }).ConfigureAwait(false);

        if (!IsReleaseStillCompatibleWithActiveChannel(release))
        {
            await DiscardIncompatibleDownloadAsync(filePath).ConfigureAwait(false);
            return;
        }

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

    private void SetFailedDownloadState(UpdateReleaseInfo? release, string message, string? keepDownloadedPath = null)
    {
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.Failed,
            AutoCheckEnabled = s.AutoCheckEnabled,
            LastCheckedUtc = s.LastCheckedUtc,
            LastSuccessfulCheckUtc = s.LastSuccessfulCheckUtc,
            SkippedVersion = s.SkippedVersion,
            AvailableRelease = release,
            IsSkippedAvailableVersion = release != null && s.IsSkippedAvailableVersion,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = !string.IsNullOrEmpty(keepDownloadedPath),
            DownloadedInstallerPath = keepDownloadedPath,
            DownloadProgress = null,
            StatusMessage = message,
            ErrorMessage = message
        });
    }

    private bool IsReleaseStillCompatibleWithActiveChannel(UpdateReleaseInfo release)
    {
        lock (_stateLock)
        {
            return UpdateChannelClassifier.IsEligibleForChannel(release.ChannelClassification, _activeChannel);
        }
    }

    private async Task DiscardIncompatibleDownloadAsync(string? filePath)
    {
        DeleteUninstalledReleaseFileSafely(filePath);
        await ClearPersistedDownloadAsync().ConfigureAwait(false);
        UpdateSnapshot(s => new UpdateStateSnapshot
        {
            CurrentVersion = s.CurrentVersion,
            Status = UpdateStatus.UpToDate,
            AutoCheckEnabled = s.AutoCheckEnabled,
            LastCheckedUtc = s.LastCheckedUtc,
            LastSuccessfulCheckUtc = s.LastSuccessfulCheckUtc,
            SkippedVersion = s.SkippedVersion,
            AvailableRelease = null,
            IsSkippedAvailableVersion = false,
            IsNotificationVisible = false,
            IsDownloadedAndVerified = false,
            DownloadedInstallerPath = null,
            VerificationResult = null,
            DownloadProgress = null,
            StatusMessage = $"You're up to date ({UpdateChannelClassifier.GetDisplayName(_activeChannel)} channel).",
            ErrorMessage = null
        });
    }

    private void DeleteUninstalledReleaseFileSafely(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_stateLock)
        {
            if (_isInstallInProgress || _state.Status == UpdateStatus.InstallationInitiated)
            {
                return;
            }
        }

        _downloadService.DeleteFileIfExists(filePath);
    }

    private async Task CleanupIncompatiblePersistedDownloadAsync(
        UpdateChannel activeChannel,
        UpdateReleaseInfo? previousRelease = null)
    {
        lock (_stateLock)
        {
            if (_isInstallInProgress || _state.Status == UpdateStatus.InstallationInitiated)
            {
                return;
            }
        }

        var settings = _settingsService.GetSettings();
        bool shouldClearMetadata = false;

        if (!string.IsNullOrWhiteSpace(settings.DownloadedInstallerVersion))
        {
            if (!SemanticVersion.TryParse(settings.DownloadedInstallerVersion, out var dlVer) || dlVer == null)
            {
                shouldClearMetadata = true;
            }
            else
            {
                var cls = UpdateChannelClassifier.ClassifyVersion(dlVer);
                if (!UpdateChannelClassifier.IsEligibleForChannel(cls, activeChannel))
                {
                    shouldClearMetadata = true;
                    DeleteUninstalledReleaseFileSafely(settings.DownloadedInstallerPath);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.DownloadedInstallerPath))
        {
            shouldClearMetadata = true;
        }

        if (previousRelease != null &&
            !UpdateChannelClassifier.IsEligibleForChannel(previousRelease.ChannelClassification, activeChannel))
        {
            var previousCandidatePath = Path.Combine(
                _downloadService.UpdatesTempDirectory,
                $"River-Setup-x64-v{previousRelease.Version.NormalizedVersion}.exe");
            DeleteUninstalledReleaseFileSafely(previousCandidatePath);

            if (string.Equals(settings.DownloadedInstallerVersion, previousRelease.Version.NormalizedVersion, StringComparison.OrdinalIgnoreCase))
            {
                shouldClearMetadata = true;
                DeleteUninstalledReleaseFileSafely(settings.DownloadedInstallerPath);
            }
        }

        if (shouldClearMetadata)
        {
            await ClearPersistedDownloadAsync().ConfigureAwait(false);
        }
    }

    private void CleanupObsoleteCachedInstallers(UpdateSettings settings)
    {
        try
        {
            lock (_stateLock)
            {
                if (_isInstallInProgress || _state?.Status == UpdateStatus.InstallationInitiated)
                {
                    return;
                }
            }

            if (SemanticVersion.TryParse(_appEnvironment.ApplicationVersion, out var currentVer) &&
                currentVer != null &&
                !string.IsNullOrWhiteSpace(settings.DownloadedInstallerVersion) &&
                SemanticVersion.TryParse(settings.DownloadedInstallerVersion, out var cachedVer) &&
                cachedVer != null)
            {
                var cachedClassification = UpdateChannelClassifier.ClassifyVersion(cachedVer);
                bool obsoleteVersion = cachedVer <= currentVer;
                bool incompatibleChannel = !UpdateChannelClassifier.IsEligibleForChannel(
                    cachedClassification, settings.EffectiveChannel);

                if (obsoleteVersion || incompatibleChannel)
                {
                    _downloadService.DeleteFileIfExists(settings.DownloadedInstallerPath);
                    _ = ClearPersistedDownloadAsync();
                }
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
            updated = ApplyInMemoryChannelState(transform(_state));
            _state = updated;
        }

        StateChanged?.Invoke(updated);
    }

    private UpdateStateSnapshot ApplyInMemoryChannelState(UpdateStateSnapshot snapshot)
    {
        if (snapshot.ReceiveTestUpdates == _receiveTestUpdates &&
            snapshot.PreferredTestChannel == _preferredTestChannel &&
            snapshot.ActiveChannel == _activeChannel)
        {
            return snapshot;
        }

        return new UpdateStateSnapshot
        {
            CurrentVersion = snapshot.CurrentVersion,
            Status = snapshot.Status,
            AutoCheckEnabled = snapshot.AutoCheckEnabled,
            ReceiveTestUpdates = _receiveTestUpdates,
            PreferredTestChannel = _preferredTestChannel,
            ActiveChannel = _activeChannel,
            LastCheckedUtc = snapshot.LastCheckedUtc,
            LastSuccessfulCheckUtc = snapshot.LastSuccessfulCheckUtc,
            SkippedVersion = snapshot.SkippedVersion,
            AvailableRelease = snapshot.AvailableRelease,
            IsSkippedAvailableVersion = snapshot.IsSkippedAvailableVersion,
            IsNotificationVisible = snapshot.IsNotificationVisible,
            IsDownloadedAndVerified = snapshot.IsDownloadedAndVerified,
            DownloadedInstallerPath = snapshot.DownloadedInstallerPath,
            VerificationResult = snapshot.VerificationResult,
            DownloadProgress = snapshot.DownloadProgress,
            StatusMessage = snapshot.StatusMessage,
            ErrorMessage = snapshot.ErrorMessage
        };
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
        _channelGate.Dispose();
        _downloadService.CleanupPartialDownloads();
    }
}
