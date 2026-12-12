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
        return new OnlineMediaSource(uri, uri.AbsoluteUri, title, extension, new Dictionary<string, string>(), true);
    }
}
