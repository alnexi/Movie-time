using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MovieTime.Core.Streaming;

public sealed partial class OnlineMediaProbe(OnlineHttpTransport transport)
{
    private const int ManifestLimit = 256 * 1024;
    public sealed record Result(Uri Uri, string? Format, OnlineMediaKind Kind, long? Size, bool IsPage);

    public async Task<Result> InspectAsync(Uri uri, CancellationToken token)
    {
        // HEAD avoids even a prefix transfer for known media. GET is only a compatibility fallback.
        var opened = await OpenWithRetryAsync(uri, HttpMethod.Head, false, token).ConfigureAwait(false);
        using (opened.Response)
        {
            if (opened.Response.IsSuccessStatusCode)
            {
                var result = Classify(opened.Uri, opened.Response);
                if (result.IsPage || result.Format != null) return result;
            }
            else if ((int)opened.Response.StatusCode is not (400 or 403 or 405 or 501))
                throw new OnlineStreamException(OnlineStreamException.FromStatus(opened.Response.StatusCode));
        }
        var fallback = await OpenWithRetryAsync(opened.Uri, HttpMethod.Get, true, token).ConfigureAwait(false);
        using (fallback.Response)
        {
            EnsureSuccess(fallback.Response);
            var result = Classify(fallback.Uri, fallback.Response);
            if (result.IsPage || result.Format != null) return result;
            var prefix = await ReadPrefixAsync(fallback.Response, 4096, token).ConfigureAwait(false);
            if (LooksLikeHtml(prefix)) return result with { IsPage = true };
            if (prefix.AsSpan().StartsWith("#EXTM3U"u8)) return result with { Kind = OnlineMediaKind.Hls, Format = "m3u8" };
            if (prefix.Length >= 8 && prefix.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return result with { Format = "mp4" };
            if (prefix.AsSpan().StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 })) return result with { Format = "mkv" };
            return result;
        }
    }

    public async Task<OnlineManifestInspector.Result> InspectManifestAsync(Uri uri, OnlineMediaKind kind, CancellationToken token)
    {
        var opened = await OpenWithRetryAsync(uri, HttpMethod.Get, false, token).ConfigureAwait(false);
        using var response = opened.Response;
        EnsureSuccess(response);
        var bytes = await ReadPrefixAsync(response, ManifestLimit + 1, token).ConfigureAwait(false);
        if (bytes.Length > ManifestLimit || opened.Uri.AbsoluteUri != uri.AbsoluteUri)
            throw new OnlineStreamException(OnlineStreamError.Manifest);
        return OnlineManifestInspector.Inspect(Encoding.UTF8.GetString(bytes), kind, opened.Uri);
    }

    // Only explicitly published video/source tags. No scripts, iframe traversal, scraping credentials, or DOM bridges.
    public async Task<IReadOnlyList<Uri>> DiscoverPublishedMediaAsync(Uri uri, CancellationToken token)
    {
        var opened = await OpenWithRetryAsync(uri, HttpMethod.Get, true, token).ConfigureAwait(false);
        using var response = opened.Response;
        EnsureSuccess(response);
        if (!IsHtml(response.Content.Headers.ContentType?.MediaType)) return Array.Empty<Uri>();
        var html = Encoding.UTF8.GetString(await ReadPrefixAsync(response, 64 * 1024, token).ConfigureAwait(false));
        var result = new List<Uri>();
        try
        {
            foreach (Match match in PublishedVideo().Matches(html))
            {
                var value = WebUtility.HtmlDecode(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
                if (Uri.TryCreate(opened.Uri, value, out var candidate) && OnlineAddressPolicy.IsWebAddress(candidate) &&
                    candidate.Scheme == opened.Uri.Scheme && candidate.IdnHost == opened.Uri.IdnHost &&
                    !result.Any(item => item.AbsoluteUri == candidate.AbsoluteUri))
                    result.Add(candidate);
                if (result.Count == 3) break;
            }
        }
        catch (RegexMatchTimeoutException) { return Array.Empty<Uri>(); }
        return result;
    }

    private async Task<(Uri Uri, HttpResponseMessage Response)> OpenWithRetryAsync(Uri uri, HttpMethod method, bool prefix, CancellationToken token)
    {
        try
        {
            var result = await transport.SendAsync(uri, method, prefix, token).ConfigureAwait(false);
            if ((int)result.Response.StatusCode is not (502 or 503 or 504) || result.Response.Headers.RetryAfter != null)
                return result;
            result.Response.Dispose();
        }
        catch (OnlineStreamException ex) when (ex.Code is OnlineStreamError.Network)
        {
            // One retry for idempotent discovery only. No repeat on throttling, TLS, DNS or authorization.
        }
        await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
        return await transport.SendAsync(uri, method, prefix, token).ConfigureAwait(false);
    }

    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new OnlineStreamException(OnlineStreamException.FromStatus(response.StatusCode));
    }

    internal static bool IsHtml(string? mime) => mime is "text/html" or "application/xhtml+xml";

    private static Result Classify(Uri uri, HttpResponseMessage response)
    {
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        var size = response.Content.Headers.ContentRange?.Length ??
            (response.StatusCode == HttpStatusCode.PartialContent ? null : response.Content.Headers.ContentLength);
        if (IsHtml(mime)) return new(uri, null, OnlineMediaKind.Progressive, null, true);
        if (mime is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/mpegurl" or "audio/x-mpegurl" || ext == "m3u8")
            return new(uri, "m3u8", OnlineMediaKind.Hls, null, false);
        if (mime == "application/dash+xml" || ext == "mpd") return new(uri, "mpd", OnlineMediaKind.Dash, null, false);
        var format = mime switch
        {
            "video/mp4" => "mp4", "video/webm" => "webm", "video/quicktime" => "mov", "video/x-matroska" => "mkv",
            "video/mp2t" => "ts", "video/mpeg" => "mpeg", "video/x-msvideo" => "avi",
            _ when (mime == null || mime == "application/octet-stream" || mime.StartsWith("video/", StringComparison.Ordinal)) &&
                OnlineMediaService.IsSupportedVideoExtension(ext) => ext,
            _ => null
        };
        return new(uri, format, OnlineMediaKind.Progressive, size, false);
    }

    private static bool LooksLikeHtml(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<byte[]> ReadPrefixAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[limit];
            var count = await stream.ReadAtLeastAsync(bytes, limit, throwOnEndOfStream: false, cancellationToken: timeout.Token).ConfigureAwait(false);
            return bytes.AsSpan(0, count).ToArray();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new OnlineStreamException(OnlineStreamError.Timeout); }
        catch (IOException) { throw new OnlineStreamException(OnlineStreamError.Network); }
    }

    [GeneratedRegex("<(?:video|source)\\s+[^<>]{0,2048}?\\s*\\bsrc\\s*=\\s*(?:\"([^\"]+)\"|'([^']+)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex PublishedVideo();
}
