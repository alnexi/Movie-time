using System.Diagnostics;
using System.Text;

namespace MovieTime.Core.Streaming;

public sealed class YtDlpExtractor(YtDlpExecutableProvider executable) : IOnlineExtractor
{
    // Limit both running processes and their pipe storage. Waiting for a slot also counts against discovery time.
    private readonly SemaphoreSlim _slots = new(2, 2);

    public async Task<string> InspectAsync(Uri uri, string extractor, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, stderr) = await RunAsync(
            uri,
            new[] { "--use-extractors", extractor, "--no-playlist", "--simulate", "--dump-single-json", "--color", "never" },
            parseProgress: null,
            TimeSpan.FromSeconds(45),
            cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) throw new OnlineStreamException(Classify(stderr));
        return stdout;
    }

    public async Task<string> DownloadAsync(Uri uri, string stagingDirectory,
        IProgress<OnlineMediaDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(stagingDirectory)) throw new DirectoryNotFoundException("The download staging folder does not exist.");
        if (Directory.EnumerateFileSystemEntries(stagingDirectory).Any()) throw new IOException("The download staging folder must be empty.");

        var outputTemplate = Path.Combine(stagingDirectory, "media.%(ext)s");
        var (exitCode, _, _) = await RunAsync(
            uri,
            new[] { "--no-playlist", "--no-overwrites", "--no-part", "--newline", "--color", "never",
                "-f", "best[acodec!=none][vcodec!=none]/best", "-o", outputTemplate },
            progress,
            TimeSpan.FromMinutes(180),
            cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) throw new OnlineStreamException(OnlineStreamError.Extractor);

        var completed = Directory.EnumerateFiles(stagingDirectory)
            .Where(path => !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (completed.Length != 1 || !OnlineMediaService.IsSupportedVideoExtension(Path.GetExtension(completed[0])))
            throw new OnlineStreamException(OnlineStreamError.Extractor);
        progress?.Report(new OnlineMediaDownloadProgress(100, $"Download saved as {Path.GetFileName(completed[0])}"));
        return completed[0];
    }

    private async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(
        Uri uri, string[] extractorArguments, IProgress<OnlineMediaDownloadProgress>? parseProgress,
        TimeSpan maximumDuration, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(maximumDuration);
        try
        {
            await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await OnlineAddressPolicy.ResolvePublicAsync(uri.IdnHost, timeout.Token).ConfigureAwait(false);
                string executablePath;
                try { executablePath = await executable.GetExecutablePathAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException)
                { throw new OnlineStreamException(OnlineStreamError.Dependency); }

                var start = new ProcessStartInfo(executablePath)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(executablePath)!
                };
                foreach (var key in start.Environment.Keys.ToArray())
                {
                    if (key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("YTDLP", StringComparison.OrdinalIgnoreCase) || key.Equals("SSL_CERT_FILE", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("REQUESTS_CA_BUNDLE", StringComparison.OrdinalIgnoreCase) || key.Equals("CURL_CA_BUNDLE", StringComparison.OrdinalIgnoreCase))
                        start.Environment.Remove(key);
                }
                // Machine-wide yt-dlp configuration, plugins, browser cookies and remote components stay out of River.
                foreach (var argument in new[]
                {
                    "--ignore-config", "--no-plugin-dirs", "--no-cache-dir", "--no-cookies", "--no-cookies-from-browser",
                    "--no-js-runtimes", "--no-remote-components", "--no-update", "--no-mark-watched", "--xff", "never",
                    "--proxy", "", "--socket-timeout", "8", "--extractor-retries", "1", "--retries", "1"
                }) start.ArgumentList.Add(argument);
                foreach (var argument in extractorArguments) start.ArgumentList.Add(argument);
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(uri.AbsoluteUri);

                timeout.Token.ThrowIfCancellationRequested();
                using var process = new Process { StartInfo = start };
                try { if (!process.Start()) throw new OnlineStreamException(OnlineStreamError.Dependency); }
                catch (System.ComponentModel.Win32Exception) { throw new OnlineStreamException(OnlineStreamError.Dependency); }
                process.StandardInput.Close();

                var output = ReadPipeAsync(process.StandardOutput, 2 * 1024 * 1024, timeout.Token);
                var error = parseProgress == null
                    ? ReadPipeAsync(process.StandardError, 32 * 1024, timeout.Token)
                    : ReadProgressAsync(process.StandardError, progress: parseProgress, timeout.Token);
                var exited = process.WaitForExitAsync(timeout.Token);
                try
                {
                    var remaining = new List<Task> { output, error, exited };
                    while (remaining.Count > 0)
                    {
                        var completed = await Task.WhenAny(remaining).ConfigureAwait(false);
                        await completed.ConfigureAwait(false);
                        remaining.Remove(completed);
                    }
                    return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
                }
                finally
                {
                    timeout.Cancel();
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    try { await Task.WhenAll(output, error, exited).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or OnlineStreamException or IOException) { }
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OnlineStreamException(OnlineStreamError.Timeout);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new OnlineStreamException(OnlineStreamException.FromNetwork(ex));
        }
    }

    private static async Task<string> ReadPipeAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (text.Length + count > limit) throw new OnlineStreamException(OnlineStreamError.Extractor);
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    /// <summary>Consumes only extractor progress lines; download diagnostics are not retained.</summary>
    private static async Task<string> ReadProgressAsync(StreamReader reader, IProgress<OnlineMediaDownloadProgress> progress, CancellationToken token)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            for (var index = 0; index < count; index++)
            {
                if (buffer[index] is '\n' or '\r')
                {
                    Report(line.ToString(), progress);
                    line.Clear();
                    continue;
                }
                if (line.Length < 4096) line.Append(buffer[index]);
            }
        }
        Report(line.ToString(), progress);
        return string.Empty;
    }

    private static void Report(string line, IProgress<OnlineMediaDownloadProgress> progress)
    {
        if (OnlineMediaService.ParseProgressPercent(line) is double percent)
            progress.Report(new OnlineMediaDownloadProgress(percent, "Downloading online video…"));
    }

    private static OnlineStreamError Classify(string stderr)
    {
        bool Has(string value) => stderr.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("DRM")) return OnlineStreamError.Protected;
        if (Has("HTTP Error 429")) return OnlineStreamError.Throttled;
        if (Has("HTTP Error 404")) return OnlineStreamError.NotFound;
        if (Has("HTTP Error 403") || Has("private video") || Has("sign in") || Has("login")) return OnlineStreamError.Authorization;
        if (Has("certificate verify")) return OnlineStreamError.Tls;
        if (Has("timed out")) return OnlineStreamError.Timeout;
        return OnlineStreamError.Extractor;
    }
}
