using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MovieTime.Core.Services;

namespace MovieTime.Core.Streaming;

/// <summary>
/// Installs one pinned yt-dlp Windows build on first website-resolution use and verifies it before execution.
/// </summary>
public sealed class YtDlpExecutableProvider : IDisposable
{
    public const string Version = "2026.12.06";
    public const string ExpectedSha256 = "ac8abef21e2c2a6a341cff7969b05497aad40390b22beb5ab1bd1cdcf8792df5";
    public const string DownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.06/yt-dlp.exe";

    private readonly IStoragePathService _storagePathService;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _installLock = new(1, 1);

    public YtDlpExecutableProvider(IStoragePathService storagePathService, HttpClient? httpClient = null)
    {
        _storagePathService = storagePathService ?? throw new ArgumentNullException(nameof(storagePathService));
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient == null;
    }

    public async Task<string> GetExecutablePathAsync(CancellationToken cancellationToken = default)
    {
        _storagePathService.EnsureDirectoriesCreated();
        var toolsDirectory = Path.Combine(_storagePathService.ConfigDirectory, "OnlineTools");
        Directory.CreateDirectory(toolsDirectory);
        var executablePath = Path.Combine(toolsDirectory, $"yt-dlp-{Version}.exe");

        if (await HasExpectedHashAsync(executablePath, cancellationToken).ConfigureAwait(false))
        {
            return executablePath;
        }

        await _installLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await HasExpectedHashAsync(executablePath, cancellationToken).ConfigureAwait(false))
            {
                return executablePath;
            }

            var partialPath = executablePath + $".{Guid.NewGuid():N}.download";
            try
            {
                using var response = await _httpClient.GetAsync(
                    DownloadUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                const int expectedSize = 23634477;
                if (response.Content.Headers.ContentLength is long length && length != expectedSize)
                    throw new InvalidDataException("The extractor download has an unexpected size.");
                await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var destination = new FileStream(
                    partialPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var buffer = new byte[65536];
                    var written = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
                    {
                        written += read;
                        if (written > expectedSize) throw new InvalidDataException("The extractor download exceeds its pinned size.");
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    if (written != expectedSize) throw new InvalidDataException("The extractor download is incomplete.");
                }

                if (!await HasExpectedHashAsync(partialPath, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The downloaded yt-dlp executable did not match its pinned SHA-256 checksum.");
                }

                File.Move(partialPath, executablePath, overwrite: true);
                return executablePath;
            }
            finally
            {
                TryDelete(partialPath);
            }
        }
        finally
        {
            _installLock.Release();
        }
    }

    private static async Task<bool> HasExpectedHashAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(ExpectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of an incomplete extractor download.
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
        _installLock.Dispose();
    }
}
