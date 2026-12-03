using System;
using System.Threading;
using System.Threading.Tasks;

namespace MovieTime.Core.Updates;

/// <summary>
/// Queries GitHub Releases metadata and official checksum asset text over HTTPS.
/// </summary>
public interface IGitHubReleaseClient
{
    Task<GitHubReleasesFetchResult> FetchReleasesAsync(
        string? eTag = null,
        string? lastModified = null,
        CancellationToken cancellationToken = default);

    Task<string?> FetchChecksumFileAsync(
        string checksumAssetUrl,
        string expectedAssetName,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Streams installer binaries securely into temporary local storage with cancellation and cleanup.
/// </summary>
public interface IInstallerDownloadService
{
    string UpdatesTempDirectory { get; }

    Task<string> DownloadInstallerAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    void CleanupPartialDownloads();

    void DeleteFileIfExists(string? filePath);
}

/// <summary>
/// Optional platform Authenticode digital signature inspection service.
/// </summary>
public interface IAuthenticodeInspector
{
    (AuthenticodeStatus Status, string Detail) InspectSignature(string filePath);
}

/// <summary>
/// Cryptographically verifies a downloaded installer against official release checksums
/// and inspects any optional Authenticode signature.
/// </summary>
public interface IInstallerVerifier
{
    Task<UpdateVerificationResult> VerifyInstallerAsync(
        string filePath,
        UpdateReleaseInfo release,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Launches a verified installer binary cleanly on the host OS, handling UAC elevation outcomes.
/// </summary>
public interface IInstallerLauncher
{
    Task<InstallerLaunchResult> LaunchInstallerAsync(
        string verifiedInstallerPath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Safe platform fallback registered in Core DI when host UI launcher is not registered.
/// </summary>
public sealed class FallbackInstallerLauncher : IInstallerLauncher
{
    public Task<InstallerLaunchResult> LaunchInstallerAsync(
        string verifiedInstallerPath,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new InstallerLaunchResult
        {
            Status = InstallerLaunchStatus.Failed,
            ErrorMessage = "Installer launcher is not available in the current host environment."
        });
    }
}

/// <summary>
/// Central coordinator for background update scheduling, manual checks, download/verification,
/// notification dismissal/skipping, and safe upgrade shutdown/launch.
/// </summary>
public interface IUpdateService : IDisposable
{
    UpdateStateSnapshot CurrentState { get; }

    event Action<UpdateStateSnapshot>? StateChanged;

    void StartBackgroundScheduler();

    Task<UpdateCheckResult> CheckForUpdatesAsync(bool isManual = false, CancellationToken cancellationToken = default);

    Task SetAutoCheckEnabledAsync(bool enabled);

    Task SetUpdateChannelAsync(bool receiveTestUpdates, UpdateChannel? preferredTestChannel = null);

    Task SkipAvailableVersionAsync();

    Task ClearSkippedVersionAsync();

    void DismissNotification();

    Task DownloadUpdateAsync(CancellationToken cancellationToken = default);

    void CancelDownload();

    Task<InstallerLaunchResult> InstallVerifiedUpdateAsync(
        Func<Task>? prepareForShutdownAsync = null,
        Action? requestAppShutdown = null,
        CancellationToken cancellationToken = default);

    Task StopAsync();
}
