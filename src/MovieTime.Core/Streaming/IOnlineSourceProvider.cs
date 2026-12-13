namespace MovieTime.Core.Streaming;

public interface IOnlineSourceProvider
{
    string Name { get; }
    bool Matches(Uri uri);
    Task<OnlineMediaSource> DiscoverAsync(Uri uri, CancellationToken cancellationToken);
}

/// <summary>Runs the pinned extractor for explicit transfers only; never for discovery or playback.</summary>
public interface IOnlineExtractor
{
    Task<string> InspectAsync(Uri uri, string extractor, CancellationToken cancellationToken);
    Task<string> DownloadAsync(Uri uri, string stagingDirectory, IProgress<OnlineMediaDownloadProgress>? progress, CancellationToken cancellationToken);
}
