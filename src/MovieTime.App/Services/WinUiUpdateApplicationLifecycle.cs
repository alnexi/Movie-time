using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.Core.Database;
using MovieTime.Core.Playback;
using MovieTime.Core.Theme;

namespace MovieTime.App.Services;

/// <summary>
/// WinUI 3 host lifecycle implementation used prior to and during verified update launches.
/// Ensures playback stops gracefully, progress and settings are flushed, and SQLite WAL is checkpointed.
/// </summary>
public sealed class WinUiUpdateApplicationLifecycle : IUpdateApplicationLifecycle
{
    private readonly IDispatcherService? _dispatcher;
    private readonly IThemeSettingsService? _themeSettings;
    private readonly IDatabaseService? _databaseService;
    private readonly IVlcPlayerService? _playerService;
    private readonly ILogger<WinUiUpdateApplicationLifecycle> _logger;

    public WinUiUpdateApplicationLifecycle(
        IDispatcherService? dispatcher = null,
        IThemeSettingsService? themeSettings = null,
        IDatabaseService? databaseService = null,
        IVlcPlayerService? playerService = null,
        ILogger<WinUiUpdateApplicationLifecycle>? logger = null)
    {
        _dispatcher = dispatcher;
        _themeSettings = themeSettings;
        _databaseService = databaseService;
        _playerService = playerService;
        _logger = logger ?? NullLogger<WinUiUpdateApplicationLifecycle>.Instance;
    }

    public async Task PrepareForInstallerLaunchAsync()
    {
        _logger.LogInformation("Preparing River application state for verified update installer launch...");

        try
        {
            if (_themeSettings != null)
            {
                await _themeSettings.FlushPendingSavesAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal error flushing theme settings before update launch.");
        }

        try
        {
            if (App.Current.MainWindow is MainWindow mw && mw.PlayerViewModel != null)
            {
                await mw.PlayerViewModel.StopPlaybackAsync().ConfigureAwait(false);
            }
            else
            {
                _playerService?.Stop();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal error stopping playback before update launch.");
        }

        try
        {
            if (_databaseService != null && _databaseService.IsInitialized)
            {
                await _databaseService.GetConnection()
                    .ExecuteScalarAsync<string>("PRAGMA wal_checkpoint(TRUNCATE);")
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal error checkpointing SQLite WAL before update launch.");
        }
    }

    public void RequestGracefulShutdown()
    {
        void CloseWindow()
        {
            try
            {
                _logger.LogInformation("Closing MainWindow gracefully to complete update installation.");
                App.Current.MainWindow?.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing MainWindow during update shutdown.");
            }
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(CloseWindow);
        }
        else
        {
            CloseWindow();
        }
    }
}
