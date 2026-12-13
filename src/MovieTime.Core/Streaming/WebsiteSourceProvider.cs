using System.Collections.ObjectModel;
using System.Text.Json;

namespace MovieTime.Core.Streaming;

public sealed class WebsiteSourceProvider(IOnlineExtractor extractor, string name, string extractorName, params string[] domains) : IOnlineSourceProvider
{
    public string Name { get; } = name;

    public bool Matches(Uri uri) => uri.Scheme == "https" && domains.Any(domain =>
        uri.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        uri.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public async Task<OnlineMediaSource> DiscoverAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            var json = await extractor.InspectAsync(uri, extractorName, cancellationToken).ConfigureAwait(false);
            return Parse(uri, json) with { Provider = Name };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            throw new OnlineStreamException(OnlineStreamError.Extractor);
        }
    }

    internal static OnlineMediaSource Parse(Uri uri, string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Read(root, "_type") is "playlist" or "multi_video")
            throw new InvalidDataException("Open a single public video link instead of a playlist.");
        if (root.TryGetProperty("has_drm", out var drm) && drm.ValueKind is JsonValueKind.True or JsonValueKind.String)
            throw new OnlineStreamException(OnlineStreamError.Protected);
        if (!Uri.TryCreate(Read(root, "url"), UriKind.Absolute, out var playbackUri))
            throw new InvalidDataException("The website did not report a playable URL.");
        OnlineAddressPolicy.Validate(playbackUri);
        if (uri.Scheme == "https" && playbackUri.Scheme != "https")
            throw new OnlineStreamException(OnlineStreamError.RestrictedAddress);
        if (uri.Scheme == "https" && playbackUri.Scheme != "https")
            throw new OnlineStreamException(OnlineStreamError.RestrictedAddress);
        var title = Read(root, "title");
        title = title == null ? null : new string(title.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(160).ToArray()).Trim();
        var ext = Read(root, "ext");
        if (ext is { Length: > 8 } || (ext != null && !ext.All(char.IsAsciiLetterOrDigit))) ext = null;
        var protocol = Read(root, "protocol");
        var kind = protocol switch
        {
            "m3u8" or "m3u8_native" => OnlineMediaKind.Hls,
            "dash" => OnlineMediaKind.Dash,
            null or "https" or "http" => OnlineMediaSource.Direct(playbackUri).Kind,
            _ => throw new OnlineStreamException(OnlineStreamError.Unsupported)
        };
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
            foreach (var item in h.EnumerateObject())
            {
                var value = item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString() : null;
                if (value is not { Length: > 0 and <= 512 } || value.Any(char.IsControl)) continue;
                if (item.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) headers["User-Agent"] = value;
                if ((item.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase) || item.Name.Equals("Referrer", StringComparison.OrdinalIgnoreCase)) &&
                    OnlineAddressPolicy.TryParse(value, out var referer) && referer.Scheme == "https" &&
                    referer.Query.Length == 0 && referer.Fragment.Length == 0 && referer.AbsolutePath == "/" && referer.IdnHost == uri.IdnHost)
                    headers["Referer"] = referer.GetLeftPart(UriPartial.Authority) + "/";
            }
        bool? live = root.TryGetProperty("is_live", out var isLive) && isLive.ValueKind is JsonValueKind.True or JsonValueKind.False ? isLive.GetBoolean() : null;
        var qualities = new List<OnlineQuality>();
        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
            foreach (var format in formats.EnumerateArray().Take(256))
                if (format.ValueKind == JsonValueKind.Object && format.TryGetProperty("height", out var height) && height.ValueKind == JsonValueKind.Number && height.TryGetInt32(out var n) && n > 0)
                    qualities.Add(new OnlineQuality($"{n}p", n, null));
        int? selected = root.TryGetProperty("height", out var selectedHeight) && selectedHeight.ValueKind == JsonValueKind.Number && selectedHeight.TryGetInt32(out var pixels) && pixels > 0 ? pixels : null;
        return new(uri, playbackUri.AbsoluteUri, string.IsNullOrWhiteSpace(title) ? uri.Host : title, ext, new ReadOnlyDictionary<string, string>(headers), false)
        {
            Kind = kind, IsLive = live, SelectedHeight = selected,
            Qualities = qualities.Distinct().OrderByDescending(q => q.Height).Take(32).ToArray(),
            DownloadCapability = OnlineDownloadCapability.ExtractedMedia
        };
    }

    private static string? Read(JsonElement root, string key) => root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
