using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MovieTime.Core.Streaming;

/// <summary>
/// Stages an explicitly requested download beside its destination and commits it only when complete.
/// </summary>
public sealed class OnlineMediaDownloadManager : IOnlineMediaDownloadManager
{
    private readonly IOnlineMediaService _mediaService;

    public OnlineMediaDownloadManager(IOnlineMediaService mediaService)
    {
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
    }

    public async Task<string> DownloadToAsync(
        OnlineMediaSource source,
        string destinationPath,
        bool replaceExistingConfirmed,
        IProgress<OnlineMediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Func<string, Task<bool>>? confirmReplacementAsync = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var selectedPath = Path.GetFullPath(destinationPath);
        if (Directory.Exists(selectedPath))
        {
            throw new IOException("The selected download destination is a folder, not a file.");
        }

        var destinationDirectory = Path.GetDirectoryName(selectedPath);
        if (string.IsNullOrWhiteSpace(destinationDirectory) || !Directory.Exists(destinationDirectory))
        {
            throw new DirectoryNotFoundException("The selected download folder no longer exists.");
        }

        if (File.Exists(selectedPath) && !replaceExistingConfirmed)
        {
            throw new IOException("The selected file already exists. Confirm replacement before downloading.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var stagingDirectory = Path.Combine(destinationDirectory, $".river-download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);

        try
        {
            var completedPath = await _mediaService.DownloadAsync(source, stagingDirectory, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var fullCompletedPath = Path.GetFullPath(completedPath);
            var stagingPrefix = Path.GetFullPath(stagingDirectory) + Path.DirectorySeparatorChar;
            if (!fullCompletedPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullCompletedPath))
            {
                throw new InvalidDataException("The download service returned a file outside its private staging folder.");
            }

            var completedExtension = Path.GetExtension(fullCompletedPath);
            if (!OnlineMediaService.IsSupportedVideoExtension(completedExtension))
            {
                throw new InvalidDataException("The completed file does not have a supported video-container extension.");
            }

            var selectedExtension = Path.GetExtension(selectedPath);
            var finalPath = selectedExtension.Equals(completedExtension, StringComparison.OrdinalIgnoreCase)
                ? selectedPath
                : Path.Combine(destinationDirectory, Path.GetFileNameWithoutExtension(selectedPath) + completedExtension);
            var replaceFinal = string.Equals(finalPath, selectedPath, StringComparison.OrdinalIgnoreCase)
                && replaceExistingConfirmed;

            if (File.Exists(finalPath) && !replaceFinal)
            {
                if (confirmReplacementAsync == null || !await confirmReplacementAsync(finalPath))
                {
                    throw new OperationCanceledException("Replacement of the completed video destination was declined.");
                }

                replaceFinal = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(fullCompletedPath, finalPath, replaceFinal);
            progress?.Report(new OnlineMediaDownloadProgress(100, $"Download saved as {Path.GetFileName(finalPath)}"));
            return finalPath;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDirectory))
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of incomplete or canceled download staging data.
            }
        }
    }
}
