using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MovieTime.Core.Streaming;

/// <summary>Discovers a single media source. Saving is delegated to a separate, explicit transfer path.</summary>
public sealed class OnlineMediaService(
    OnlineMediaProbe probe, IEnumerable<IOnlineSourceProvider> providers, OnlineProgressiveTransfer transfer,
    IOnlineExtractor extractor, ILogger<OnlineMediaService>? logger = null) : IOnlineMediaService
{
    private readonly ILogger<OnlineMediaService> _logger = logger ?? NullLogger<OnlineMediaService>.Instance;
    private readonly IOnlineSourceProvider[] _providers = providers.ToArray();

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3g2", ".3gp", ".asf", ".avi", ".divx", ".flv", ".m2t", ".m2ts", ".m2v", ".m4v",
        ".mkv", ".mov", ".mp4", ".mpe", ".mpeg", ".mpg", ".mpv", ".mts", ".mxf", ".nsv",
        ".ogm", ".ogv", ".qt", ".rm", ".rmvb", ".ts", ".vob", ".webm", ".wmv"
    };

    public async Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default)
    {
        if (!OnlineAddressPolicy.IsWebAddress(sourceUri)) throw new OnlineStreamException(OnlineStreamError.InvalidUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        var ct = timeout.Token;
        var clock = Stopwatch.StartNew();
        var provider = _providers.FirstOrDefault(p => p.Matches(sourceUri));
        try
        {
            OnlineMediaSource source;
            if (provider != null && !IsDirectMediaUri(sourceUri))
            {
                source = await provider.DiscoverAsync(sourceUri, ct).ConfigureAwait(false);
                // Prefer the extractor's actual selected URL and headers. Connection policy re-checks the resolved host.
            }
            else
            {
                var detected = await probe.InspectAsync(sourceUri, ct).ConfigureAwait(false);
                if (detected.IsPage)
                {
                    provider = _providers.FirstOrDefault(p => p.Matches(detected.Uri));
                    if (provider != null)
                    {
                        source = await provider.DiscoverAsync(detected.Uri, ct).ConfigureAwait(false);
                    }
                    else
                        source = await DiscoverPublishedAsync(detected.Uri, ct).ConfigureAwait(false);
                }
                else
                    source = await PrepareDirectAsync(detected, ct).ConfigureAwait(false);
            }
            _logger.LogInformation("Online discovery completed using {Strategy}/{Kind} in {ElapsedMs}ms.", source.Strategy, source.Kind, clock.ElapsedMilliseconds);
            return source with { OriginalUri = sourceUri };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Online discovery timed out after {ElapsedMs}ms.", clock.ElapsedMilliseconds);
            throw new OnlineStreamException(OnlineStreamError.Timeout);
        }
        catch (OnlineStreamException ex)
        {
            _logger.LogInformation("Online discovery failed ({Code}) after {ElapsedMs}ms.", ex.Code, clock.ElapsedMilliseconds);
            throw;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new OnlineStreamException(OnlineStreamException.FromNetwork(ex));
        }
    }

    private async Task<OnlineMediaSource> DiscoverPublishedAsync(Uri uri, CancellationToken token)
    {
        foreach (var candidate in await probe.DiscoverPublishedMediaAsync(uri, token).ConfigureAwait(false))
        {
            try
            {
                var detected = await probe.InspectAsync(candidate, token).ConfigureAwait(false);
                if (!detected.IsPage && detected.Format != null)
                {
                    var source = await PrepareDirectAsync(detected, token).ConfigureAwait(false);
                    return source with { IsDirectSource = false, Provider = "Published web media", DownloadCapability = OnlineDownloadCapability.Unavailable };
                }
            }
            catch (OnlineStreamException ex) when (ex.Code is OnlineStreamError.NotFound or OnlineStreamError.Manifest or OnlineStreamError.Unsupported) { }
        }
        return await DiscoverWithExtractorAsync(uri, token).ConfigureAwait(false);
    }

    // Generic extractor fallback for public sites that River has no dedicated adapter for.
    private async Task<OnlineMediaSource> DiscoverWithExtractorAsync(Uri uri, CancellationToken token)
    {
        try
        {
            var json = await extractor.InspectAsync(uri, "default", token).ConfigureAwait(false);
            return WebsiteSourceProvider.Parse(uri, json) with { Provider = "Website extractor" };
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            throw new OnlineStreamException(OnlineStreamError.Extractor);
        }
    }

    private async Task<OnlineMediaSource> PrepareDirectAsync(OnlineMediaProbe.Result detected, CancellationToken token)
    {
        if (detected.Format == null) throw new OnlineStreamException(OnlineStreamError.Unsupported);
        var source = OnlineMediaSource.Direct(detected.Uri) with { Format = detected.Format, Kind = detected.Kind, SizeBytes = detected.Size };
        if (detected.Kind != OnlineMediaKind.Progressive)
        {
            var manifest = await probe.InspectManifestAsync(detected.Uri, detected.Kind, token).ConfigureAwait(false);
            return source with { Qualities = manifest.Qualities, IsLive = manifest.IsLive };
        }
        return source;
    }

    public Task<string> DownloadAsync(OnlineMediaSource source, string stagingDirectory, IProgress<OnlineMediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.DownloadCapability switch
        {
            OnlineDownloadCapability.ProgressiveFile => transfer.DownloadAsync(source, stagingDirectory, progress, cancellationToken),
            OnlineDownloadCapability.ExtractedMedia => extractor.DownloadAsync(source.OriginalUri, stagingDirectory, progress, cancellationToken),
            _ => throw new OnlineStreamException(OnlineStreamError.Unsupported)
        };
    }

    public static bool IsDirectMediaUri(Uri uri)
    {
        var extension = Path.GetExtension(uri.AbsolutePath);
        return IsSupportedVideoExtension(extension) || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSupportedVideoExtension(string? extension) => !string.IsNullOrWhiteSpace(extension) &&
        VideoExtensions.Contains(extension.StartsWith('.') ? extension : "." + extension);

    public static OnlineMediaSource ParseSingleVideoJson(Uri originalUri, string json) => WebsiteSourceProvider.Parse(originalUri, json);

    public static double? ParseProgressPercent(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var match = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)%", RegexOptions.CultureInvariant);
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, 0, 100) : null;
    }
}
