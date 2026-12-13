using System;
using System.Collections.Generic;
using System.IO;

namespace MovieTime.Core.Streaming;

/// <summary>
/// A resolved online source and the limited request headers supported by River's LibVLC build.
/// </summary>
public sealed record OnlineMediaSource(
    Uri OriginalUri,
    string PlaybackUrl,
    string Title,
    string? Format,
    IReadOnlyDictionary<string, string> HttpHeaders,
    bool IsDirectSource)
{
    public OnlineMediaKind Kind { get; init; }
    public OnlinePlaybackStrategy Strategy => IsDirectSource ? OnlinePlaybackStrategy.Native : OnlinePlaybackStrategy.ExtractedNative;
    public string Provider { get; init; } = "Direct media";
    public IReadOnlyList<OnlineQuality> Qualities { get; init; } = Array.Empty<OnlineQuality>();
    public bool? IsLive { get; init; }
    public OnlineDownloadCapability DownloadCapability { get; init; }
    public long? SizeBytes { get; init; }
    public int? SelectedHeight { get; init; }
    public bool CanDownload => DownloadCapability != OnlineDownloadCapability.Unavailable;
    // Do not print record fields containing signed URLs or website-controlled titles.
    public override string ToString() => $"OnlineMediaSource ({Strategy}, {Kind})";

    public static OnlineMediaSource Direct(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var fileName = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        var title = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = uri.Host;
        }

        var extension = Path.GetExtension(fileName).TrimStart('.');
        return new OnlineMediaSource(uri, uri.AbsoluteUri, title, extension, new Dictionary<string, string>(), true)
        {
            Kind = extension.ToLowerInvariant() switch { "m3u8" => OnlineMediaKind.Hls, "mpd" => OnlineMediaKind.Dash, _ => OnlineMediaKind.Progressive },
            DownloadCapability = extension.ToLowerInvariant() is "m3u8" or "mpd"
                ? OnlineDownloadCapability.ExtractedMedia
                : OnlineMediaService.IsSupportedVideoExtension(extension)
                    ? OnlineDownloadCapability.ProgressiveFile
                    : OnlineDownloadCapability.Unavailable
        };
    }
}
