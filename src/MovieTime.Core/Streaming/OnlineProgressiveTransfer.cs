using System.Diagnostics;
using System.Net;

namespace MovieTime.Core.Streaming;

/// <summary>Only explicit transfers use this service. It never extracts, starts a player, or commits a destination.</summary>
public sealed class OnlineProgressiveTransfer(OnlineHttpTransport transport)
{
    public async Task<string> DownloadAsync(OnlineMediaSource source, string directory, IProgress<OnlineMediaDownloadProgress>? progress, CancellationToken token)
    {
        if (!source.IsDirectSource || !source.CanDownload || source.Kind != OnlineMediaKind.Progressive ||
            !OnlineMediaService.IsSupportedVideoExtension(source.Format) || !OnlineAddressPolicy.TryParse(source.PlaybackUrl, out var uri))
            throw new OnlineStreamException(OnlineStreamError.Unsupported);
        if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
            throw new OnlineStreamException(OnlineStreamError.Storage);

        var opened = await transport.SendAsync(uri, HttpMethod.Get, false, token).ConfigureAwait(false);
        using var response = opened.Response;
        OnlineMediaProbe.EnsureSuccess(response);
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0 ||
            (mime != null && mime != "application/octet-stream" && !mime.StartsWith("video/", StringComparison.Ordinal)))
            throw new OnlineStreamException(OnlineStreamError.Unsupported);
        var length = response.Content.Headers.ContentLength;
        var path = Path.Combine(directory, "media." + source.Format!.TrimStart('.').ToLowerInvariant());
        var completed = false;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (!string.IsNullOrEmpty(root) && !root.StartsWith("\\\\", StringComparison.Ordinal) &&
                length is > 0 && new DriveInfo(root).AvailableFreeSpace < length)
                throw new OnlineStreamException(OnlineStreamError.Storage);

            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[65536];
                var timer = Stopwatch.StartNew();
                long total = 0, lastProgress = 0;
                while (true)
                {
                    int read;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(20));
                        try { read = await input.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new OnlineStreamException(OnlineStreamError.Timeout); }
                        catch (IOException) { throw new OnlineStreamException(OnlineStreamError.Network); }
                    }
                    if (read == 0) break;
                    if (total == 0 && LooksExecutableOrHtml(buffer.AsSpan(0, read)))
                        throw new OnlineStreamException(OnlineStreamError.Unsupported);
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    total += read;
                    if (timer.ElapsedMilliseconds - lastProgress >= 300)
                    {
                        lastProgress = timer.ElapsedMilliseconds;
                        var speed = total / timer.Elapsed.TotalSeconds;
                        var eta = length is > 0 && total < length ? (length.Value - total) / speed : (double?)null;
                        progress?.Report(new OnlineMediaDownloadProgress(length is > 0 ? Math.Min(100, total * 100.0 / length.Value) : null,
                            "Downloading video…", speed, eta));
                    }
                }
                if (total == 0 || (length != null && total != length)) throw new OnlineStreamException(OnlineStreamError.Network);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            completed = true;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new OnlineStreamException(OnlineStreamError.Storage); }
        finally
        {
            if (!completed)
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool LooksExecutableOrHtml(ReadOnlySpan<byte> start) => start.StartsWith("MZ"u8) ||
        start.StartsWith("\x7f"u8) || start.StartsWith("<"u8) || start.StartsWith("#EXTM3U"u8);
}
