using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MovieTime.Core.Streaming;

/// <summary>
/// Supports direct LibVLC URLs, yt-dlp website resolution, and downloads isolated from playback.
/// </summary>
public sealed class OnlineMediaService : IOnlineMediaService, IDisposable
{
    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3g2", ".3gp", ".asf", ".avi", ".divx", ".flv", ".m2t", ".m2ts", ".m2v", ".m4v",
        ".mkv", ".mov", ".mp4", ".mpe", ".mpeg", ".mpg", ".mpv", ".mts", ".mxf", ".nsv",
        ".ogm", ".ogv", ".qt", ".rm", ".rmvb", ".ts", ".vob", ".webm", ".wmv", ".m3u8", ".mpd"
    };

    private static readonly HashSet<string> ManifestExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m3u8", ".mpd"
    };

    private static readonly Regex ProgressPercentRegex = new(@"(?<percent>\d{1,3}(?:\.\d+)?)%", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly YtDlpExecutableProvider _executableProvider;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<OnlineMediaService> _logger;

    public OnlineMediaService(
        YtDlpExecutableProvider executableProvider,
        ILogger<OnlineMediaService>? logger = null,
        HttpClient? httpClient = null)
    {
        _executableProvider = executableProvider ?? throw new ArgumentNullException(nameof(executableProvider));
        _logger = logger ?? NullLogger<OnlineMediaService>.Instance;
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient == null;
    }

    public async Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default)
    {
        ValidateHttpUri(sourceUri);
        if (IsDirectMediaUri(sourceUri))
        {
            return OnlineMediaSource.Direct(sourceUri);
        }

        var executablePath = await _executableProvider.GetExecutablePathAsync(cancellationToken).ConfigureAwait(false);
        var arguments = new[]
        {
            "--no-warnings",
            "--no-playlist",
            "--skip-download",
            "--dump-single-json",
            "--no-progress",
            "-f",
            "best[acodec!=none][vcodec!=none]/best",
            sourceUri.AbsoluteUri
        };

        var result = await RunYtDlpAsync(executablePath, arguments, progress: null, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _logger.LogInformation("Online extractor did not resolve a website link (exit code {ExitCode}).", result.ExitCode);
            throw new InvalidOperationException(
                "River could not resolve this website link. The site may not be supported, may require sign-in, or may restrict access. DRM and access restrictions are not bypassed.");
        }

        return ParseSingleVideoJson(sourceUri, result.StandardOutput);
    }

    public async Task<string> DownloadAsync(
        OnlineMediaSource source,
        string stagingDirectory,
        IProgress<OnlineMediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        ValidateHttpUri(source.OriginalUri);

        if (!Directory.Exists(stagingDirectory))
        {
            throw new DirectoryNotFoundException("The selected download staging folder does not exist.");
        }
        if (Directory.EnumerateFileSystemEntries(stagingDirectory).Any())
        {
            throw new IOException("The download staging folder must be empty.");
        }

        try
        {
            if (source.IsDirectSource && IsDirectFileDownload(source.OriginalUri))
            {
                return await DownloadDirectFileAsync(source.OriginalUri, stagingDirectory, progress, cancellationToken).ConfigureAwait(false);
            }

            var executablePath = await _executableProvider.GetExecutablePathAsync(cancellationToken).ConfigureAwait(false);
            var outputTemplate = Path.Combine(stagingDirectory, "media.%(ext)s");
            var arguments = new[]
            {
                "--no-warnings",
                "--no-playlist",
                "--no-overwrites",
                "--no-part",
                "--newline",
                "-f",
                "best[acodec!=none][vcodec!=none]/best",
                "-o",
                outputTemplate,
                source.OriginalUri.AbsoluteUri
            };

            var result = await RunYtDlpAsync(executablePath, arguments, progress, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "The selected source could not be downloaded. The site may require sign-in, restrict downloads, or use a format that needs external tools.");
            }

            var completedFiles = Directory.EnumerateFiles(stagingDirectory)
                .Where(path => !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (completedFiles.Length != 1)
            {
                throw new InvalidDataException("The extractor did not produce exactly one completed video file.");
            }

            progress?.Report(new OnlineMediaDownloadProgress(100, "Download complete"));
            return completedFiles[0];
        }
        catch
        {
            DeleteStagingFiles(stagingDirectory);
            throw;
        }
    }

    public static bool IsDirectMediaUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return DirectMediaExtensions.Contains(Path.GetExtension(uri.AbsolutePath));
    }

    public static bool IsSupportedVideoExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var normalized = extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
        return DirectMediaExtensions.Contains(normalized) && !ManifestExtensions.Contains(normalized);
    }

    public static OnlineMediaSource ParseSingleVideoJson(Uri originalUri, string json)
    {
        ArgumentNullException.ThrowIfNull(originalUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("_type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
            && typeElement.GetString() is "playlist" or "multi_video")
        {
            throw new InvalidDataException("This link contains multiple videos. Open a single video link instead.");
        }

        if (!root.TryGetProperty("url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out var playbackUri))
        {
            throw new InvalidDataException("The website extractor did not return a playable media URL.");
        }
        ValidateHttpUri(playbackUri);

        var title = ReadString(root, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = originalUri.Host;
        }

        var format = ReadString(root, "ext");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("http_headers", out var headersElement) && headersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in headersElement.EnumerateObject())
            {
                // LibVLC 3 supports only User-Agent and Referer as per-media HTTP headers.
                // Never pass cookies or authorization data into playback options.
                if ((header.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    && header.Value.ValueKind == JsonValueKind.String)
                {
                    var value = header.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && !value.Contains('\r') && !value.Contains('\n'))
                    {
                        headers[header.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ? "User-Agent" : "Referer"] = value;
                    }
                }
            }
        }

        return new OnlineMediaSource(originalUri, playbackUri.AbsoluteUri, title, format, headers, false);
    }

    public static double? ParseProgressPercent(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var match = ProgressPercentRegex.Match(line);
        if (!match.Success || !double.TryParse(match.Groups["percent"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent))
        {
            return null;
        }

        return Math.Clamp(percent, 0, 100);
    }

    private async Task<string> DownloadDirectFileAsync(
        Uri uri,
        string stagingDirectory,
        IProgress<OnlineMediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var extension = Path.GetExtension(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(extension) || ManifestExtensions.Contains(extension))
        {
            extension = ".bin";
        }
        var outputPath = Path.Combine(stagingDirectory, "media" + extension);

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(
            outputPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[64 * 1024];
        long totalRead = 0;
        var contentLength = response.Content.Headers.ContentLength;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            totalRead += read;
            double? percent = contentLength is > 0 ? Math.Clamp(totalRead * 100.0 / contentLength.Value, 0, 100) : null;
            progress?.Report(new OnlineMediaDownloadProgress(percent, "Downloading direct video URL"));
        }

        progress?.Report(new OnlineMediaDownloadProgress(100, "Download complete"));
        return outputPath;
    }

    private static bool IsDirectFileDownload(Uri uri)
    {
        var extension = Path.GetExtension(uri.AbsolutePath);
        return DirectMediaExtensions.Contains(extension) && !ManifestExtensions.Contains(extension);
    }

    private async Task<ProcessResult> RunYtDlpAsync(
        string executablePath,
        IEnumerable<string> arguments,
        IProgress<OnlineMediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            throw new InvalidOperationException("The online video extractor could not be started.");
        }

        var standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardErrorTask = ReadStandardErrorAsync(process, progress, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var standardOutput = await standardOutputTask.ConfigureAwait(false);
            await standardErrorTask.ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, standardOutput);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // The process may have exited between checking and killing.
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort process shutdown after cancellation.
            }
            throw;
        }
    }

    private static async Task ReadStandardErrorAsync(
        Process process,
        IProgress<OnlineMediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                return;
            }

            var percent = ParseProgressPercent(line);
            if (percent.HasValue)
            {
                progress?.Report(new OnlineMediaDownloadProgress(percent, "Downloading online video"));
            }
        }
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static void ValidateHttpUri(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Enter a valid HTTP or HTTPS video URL without embedded login credentials.", nameof(uri));
        }
    }

    private static void DeleteStagingFiles(string stagingDirectory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(stagingDirectory))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // Best-effort cleanup; the caller also removes the unique staging directory.
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private readonly record struct ProcessResult(int ExitCode, string StandardOutput);
}
