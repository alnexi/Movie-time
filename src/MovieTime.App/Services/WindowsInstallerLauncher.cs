using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Updates;

namespace MovieTime.App.Services;

/// <summary>
/// Launches verified River setup executables from the isolated updates temp folder,
/// allowing Windows to prompt for UAC elevation cleanly and detecting user UAC cancellation.
/// </summary>
public sealed class WindowsInstallerLauncher : IInstallerLauncher
{
    private const int ErrorCancelled = 1223;

    private readonly IInstallerDownloadService _downloadService;
    private readonly ILogger<WindowsInstallerLauncher> _logger;

    public WindowsInstallerLauncher(
        IInstallerDownloadService downloadService,
        ILogger<WindowsInstallerLauncher>? logger = null)
    {
        _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
        _logger = logger ?? NullLogger<WindowsInstallerLauncher>.Instance;
    }

    public async Task<InstallerLaunchResult> LaunchInstallerAsync(
        string verifiedInstallerPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(verifiedInstallerPath) || !File.Exists(verifiedInstallerPath))
        {
            return new InstallerLaunchResult
            {
                Status = InstallerLaunchStatus.FileNotFound,
                ErrorMessage = "The verified installer file is no longer present on disk."
            };
        }

        // Security invariant: only execute .exe inside the controlled Temp\Updates directory
        var fullInstallerPath = Path.GetFullPath(verifiedInstallerPath);
        var updatesDir = Path.GetFullPath(_downloadService.UpdatesTempDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!fullInstallerPath.StartsWith(updatesDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fullInstallerPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Blocked attempt to launch installer outside approved temp updates path: {Path}", fullInstallerPath);
            return new InstallerLaunchResult
            {
                Status = InstallerLaunchStatus.Failed,
                ErrorMessage = "Security check blocked launching an installer from an unapproved location."
            };
        }

        return await Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var startInfo = new ProcessStartInfo
                {
                    FileName = fullInstallerPath,
                    Arguments = "--update",
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(fullInstallerPath) ?? Environment.SystemDirectory
                };

                using var proc = Process.Start(startInfo);
                if (proc == null)
                {
                    return new InstallerLaunchResult
                    {
                        Status = InstallerLaunchStatus.Failed,
                        ErrorMessage = "Windows could not start the River installer process."
                    };
                }

                _logger.LogInformation("Launched verified installer process PID={Pid} from {Path}.", proc.Id, fullInstallerPath);
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.Launched
                };
            }
            catch (Win32Exception win32Ex) when (win32Ex.NativeErrorCode == ErrorCancelled)
            {
                _logger.LogInformation("Windows UAC elevation prompt cancelled by user.");
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.UacCancelled,
                    ErrorMessage = "Administrator permission was declined."
                };
            }
            catch (OperationCanceledException)
            {
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.Failed,
                    ErrorMessage = "Installation launch was cancelled."
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed launching verified installer {Path}.", fullInstallerPath);
                return new InstallerLaunchResult
                {
                    Status = InstallerLaunchStatus.Failed,
                    ErrorMessage = "Failed to start the River installer."
                };
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}
