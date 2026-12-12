using System;
using System.Threading;
using System.Threading.Tasks;

namespace MovieTime.Core.Streaming;

/// <summary>
/// Commits an explicitly requested online-media download to a user-selected destination.
/// </summary>
public interface IOnlineMediaDownloadManager
{
    Task<string> DownloadToAsync(
        OnlineMediaSource source,
        string destinationPath,
        bool replaceExistingConfirmed,
        IProgress<OnlineMediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Func<string, Task<bool>>? confirmReplacementAsync = null);
}
