using System.Threading.Tasks;

namespace MovieTime.App.Common;

/// <summary>
/// Coordinates graceful state flushing, playback shutdown, and window closure
/// immediately before launching an elevated River installer update.
/// </summary>
public interface IUpdateApplicationLifecycle
{
    /// <summary>
    /// Flushes pending playback progress, theme settings, and stops active playback safely.
    /// </summary>
    Task PrepareForInstallerLaunchAsync();

    /// <summary>
    /// Requests the main River window/application to shut down cleanly after installer launch succeeds.
    /// </summary>
    void RequestGracefulShutdown();
}
