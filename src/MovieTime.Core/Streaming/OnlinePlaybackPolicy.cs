namespace MovieTime.Core.Streaming;

public enum OnlineMediaKind { Progressive, Hls, Dash }
public enum OnlinePlaybackStrategy { Native, ExtractedNative }
// Unavailable is the default so a partially described source never implies a supported transfer.
public enum OnlineDownloadCapability { Unavailable, ProgressiveFile, ExtractedMedia }

public sealed record OnlineQuality(string Label, int? Height, long? BitsPerSecond);

/// <summary>The adaptive engine owns segment selection; these values are targets, not measured buffer durations.</summary>
public static class OnlinePlaybackPolicy
{
    public static int NetworkCacheMilliseconds(OnlineMediaKind kind) => kind switch
    {
        OnlineMediaKind.Hls or OnlineMediaKind.Dash => 1500,
        _ => 800
    };
}
