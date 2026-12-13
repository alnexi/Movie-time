using System;
using System.Threading;
using System.Threading.Tasks;

namespace MovieTime.Core.Streaming;

public sealed record OnlineMediaDownloadProgress(double? Percent, string? Status = null, double? BytesPerSecond = null, double? SecondsRemaining = null);

/// <summary>
/// Resolves public website links to media URLs and performs explicitly requested downloads.
/// </summary>
public interface IOnlineMediaService
{
    Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes one selected video into an empty staging directory and returns its completed path.
    /// The caller owns the directory and must atomically move or remove the result.
    /// </summary>
    Task<string> DownloadAsync(
        OnlineMediaSource source,
        string stagingDirectory,
        IProgress<OnlineMediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
