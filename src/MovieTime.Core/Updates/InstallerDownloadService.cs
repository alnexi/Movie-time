using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Services;

namespace MovieTime.Core.Updates;

/// <summary>
/// Downloads River installer assets asynchronously into %LocalAppData%\MovieTime\Temp\Updates,
/// enforcing HTTPS GitHub origins, disk space validation, live progress telemetry, and partial file cleanup.
/// </summary>
public sealed class InstallerDownloadService : IInstallerDownloadService, IDisposable
{
    private const int BufferSizeBytes = 65536;
    private const long SafetyDiskBufferBytes = 100L * 1024L * 1024L;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);

    private readonly IStoragePathService _storagePathService;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<InstallerDownloadService> _logger;

    public string UpdatesTempDirectory => Path.Combine(_storagePathService.TempDirectory, "Updates");

    public InstallerDownloadService(
        IStoragePathService storagePathService,
        HttpClient? httpClient = null,
        ILogger<InstallerDownloadService>? logger = null)
    {
        _storagePathService = storagePathService ?? throw new ArgumentNullException(nameof(storagePathService));
        _logger = logger ?? NullLogger<InstallerDownloadService>.Instance;

        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = DownloadTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<string> DownloadInstallerAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        if (!string.Equals(release.InstallerAssetName, UpdateSecurityPolicy.ExpectedInstallerFileName, StringComparison.OrdinalIgnoreCase) ||
            !UpdateSecurityPolicy.IsValidOfficialAssetUrl(release.InstallerDownloadUrl, UpdateSecurityPolicy.ExpectedInstallerFileName))
        {
            throw new UpdateSecurityException(
                $"Blocked installer download because URL '{release.InstallerDownloadUrl}' does not target the official River installer asset.");
        }

        Directory.CreateDirectory(UpdatesTempDirectory);
        CleanupPartialDownloads();

        var finalFileName = $"River-Setup-x64-v{release.Version.NormalizedVersion}.exe";
        var finalPath = Path.Combine(UpdatesTempDirectory, finalFileName);
        var partialPath = finalPath + ".partial";

        EnsureSufficientDiskSpace(release.InstallerSizeBytes);

        // Clean up any stale partial artifact before streaming
        DeleteFileIfExists(partialPath);

        try
        {
            using var response = await SendWithValidatedRedirectsAsync(
                new Uri(release.InstallerDownloadUrl, UriKind.Absolute),
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Failed to download installer (HTTP {(int)response.StatusCode}).");
            }

            long? totalBytes = response.Content.Headers.ContentLength
                ?? (release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null);

            if (totalBytes.HasValue)
            {
                EnsureSufficientDiskSpace(totalBytes.Value);
            }

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partialPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSizeBytes,
                useAsync: true))
            {
                var buffer = new byte[BufferSizeBytes];
                long totalRead = 0;

                var startTicks = Environment.TickCount64;
                var lastReportTicks = startTicks;
                var lastWindowTicks = startTicks;
                long lastWindowBytes = 0;
                double smoothedBytesPerSec = 0;

                while (true)
                {
                    int read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;

                    long nowTicks = Environment.TickCount64;
                    long windowMs = nowTicks - lastWindowTicks;
                    if (windowMs >= 250)
                    {
                        double instantRate = (totalRead - lastWindowBytes) / (windowMs / 1000.0);
                        smoothedBytesPerSec = smoothedBytesPerSec <= 0
                            ? instantRate
                            : (smoothedBytesPerSec * 0.65) + (instantRate * 0.35);
                        lastWindowTicks = nowTicks;
                        lastWindowBytes = totalRead;
                    }

                    if (nowTicks - lastReportTicks >= 100)
                    {
                        lastReportTicks = nowTicks;
                        ReportProgress(progress, totalRead, totalBytes, smoothedBytesPerSec);
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                // Detect truncated/incomplete HTTP stream if server specified exact byte count
                if (response.Content.Headers.ContentLength is long expectedLength && totalRead != expectedLength)
                {
                    throw new IOException(
                        $"Download incomplete: received {totalRead} of {expectedLength} expected bytes.");
                }

                if (release.InstallerSizeBytes > 0 && totalRead != release.InstallerSizeBytes)
                {
                    throw new IOException(
                        $"Download incomplete: received {totalRead} of {release.InstallerSizeBytes} expected release bytes.");
                }

                if (totalRead == 0)
                {
                    throw new IOException("Downloaded installer file was empty.");
                }

                long totalElapsedMs = Math.Max(1, Environment.TickCount64 - startTicks);
                double finalSpeed = smoothedBytesPerSec > 0
                    ? smoothedBytesPerSec
                    : totalRead / (totalElapsedMs / 1000.0);
                ReportProgress(progress, totalRead, totalBytes ?? totalRead, finalSpeed);
            }

            File.Move(partialPath, finalPath, overwrite: true);
            _logger.LogInformation("Downloaded installer candidate to temporary path: {Path}", finalPath);
            return finalPath;
        }
        catch (OperationCanceledException)
        {
            DeleteFileIfExists(partialPath);
            _logger.LogInformation("Installer download cancelled; temporary partial file cleaned up.");
            throw;
        }
        catch (Exception ex)
        {
            DeleteFileIfExists(partialPath);
            _logger.LogWarning(ex, "Installer download failed; cleaned up partial file {Path}.", partialPath);
            throw;
        }
    }

    public void CleanupPartialDownloads()
    {
        try
        {
            if (!Directory.Exists(UpdatesTempDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(UpdatesTempDirectory, "*.partial"))
            {
                DeleteFileIfExists(file);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Non-fatal error cleaning up partial update files.");
        }
    }

    public void DeleteFileIfExists(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete temporary update file {Path}.", filePath);
        }
    }

    private void EnsureSufficientDiskSpace(long requiredBytes)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        try
        {
            var root = Path.GetPathRoot(UpdatesTempDirectory);
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            long needed = requiredBytes + SafetyDiskBufferBytes;
            if (drive.AvailableFreeSpace < needed)
            {
                throw new IOException(
                    $"Insufficient disk space on drive {drive.Name.TrimEnd('\\')} to download and verify the update.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore DriveInfo failures on synthetic/UNC paths
        }
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.ParseAdd($"River-Updater/{AppConstants.ApplicationVersion}");

            var response = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location == null)
            {
                throw new UpdateSecurityException("Installer download returned a redirect without a Location header.");
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!UpdateSecurityPolicy.IsValidDownloadRedirectUrl(nextUri))
            {
                throw new UpdateSecurityException($"Blocked installer download redirect to untrusted host '{nextUri.Host}'.");
            }

            currentUri = nextUri;
        }

        throw new UpdateSecurityException("Exceeded maximum redirect count during installer download.");
    }

    private static void ReportProgress(
        IProgress<UpdateDownloadProgress>? progress,
        long totalRead,
        long? totalBytes,
        double bytesPerSecond)
    {
        if (progress == null) return;

        double ratio = totalBytes is > 0
            ? Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0)
            : 0.0;

        TimeSpan? eta = null;
        if (totalBytes is > 0 && bytesPerSecond >= 1024 && totalBytes.Value >= totalRead)
        {
            double remainingSec = (totalBytes.Value - totalRead) / bytesPerSecond;
            eta = TimeSpan.FromSeconds(Math.Clamp(remainingSec, 0, 86400));
        }

        progress.Report(new UpdateDownloadProgress
        {
            ProgressRatio = ratio,
            BytesDownloaded = totalRead,
            TotalBytes = totalBytes,
            BytesPerSecond = Math.Max(0, bytesPerSecond),
            EstimatedRemaining = eta
        });
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.MovedPermanently ||
        statusCode == HttpStatusCode.Found ||
        statusCode == HttpStatusCode.SeeOther ||
        statusCode == HttpStatusCode.TemporaryRedirect ||
        statusCode == HttpStatusCode.PermanentRedirect;

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
