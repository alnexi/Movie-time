using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;

namespace MovieTime.App;

/// <summary>
/// A native playback window with an isolated LibVLC service and player view model.
/// </summary>
public sealed partial class PlaybackWindow : Window
{
    private readonly PlayerViewModel _playerViewModel;
    private readonly VlcPlayerService _playerService;
    private readonly Action<PlaybackWindow>? _closedCallback;
    private Task? _cleanupTask;
    private bool _closeRequested;

    public string FilePath { get; }
    public Task CleanupTask => _cleanupTask ?? Task.CompletedTask;

    public PlaybackWindow(
        string filePath,
        PlayerViewModel playerViewModel,
        VlcPlayerService playerService,
        Action<PlaybackWindow>? closedCallback = null)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _playerViewModel = playerViewModel ?? throw new ArgumentNullException(nameof(playerViewModel));
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _closedCallback = closedCallback;

        InitializeComponent();
        PlaybackPlayerView.ViewModel = _playerViewModel;
        PlaybackPlayerView.UsePlayerService(_playerService);

        // Attach the surface before any media is opened so the player waits for this window's
        // Direct3D11 swap chain instead of creating a LibVLC instance that opens its own output
        // window. The main window attaches through the same call before InitializeAsync runs.
        PlaybackPlayerView.EnsureVideoSurfaceAttached();

        _playerViewModel.NavigationRequested += OnNavigationRequested;
        _playerViewModel.FullscreenToggled += OnFullscreenToggled;
        Closed += OnWindowClosed;

        Title = Path.GetFileNameWithoutExtension(filePath);
        try
        {
            AppWindow?.Resize(new Windows.Graphics.SizeInt32(1280, 800));
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath))
            {
                AppWindow?.SetIcon(iconPath);
            }
        }
        catch
        {
            // Best effort window sizing and icon.
        }
    }

    public void StartPlayback(
        string filePath,
        int? movieId = null,
        int? episodeId = null,
        System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)>? queue = null,
        int startIndex = 0)
    {
        if (queue == null)
        {
            _ = _playerViewModel.InitializeAsync(filePath, movieId, episodeId);
        }
        else
        {
            _ = _playerViewModel.InitializeWithPlaylistAsync(filePath, movieId, queue, startIndex);
        }
    }

    public Task CloseAndWaitAsync()
    {
        if (!_closeRequested)
        {
            _closeRequested = true;
            Close();
        }

        return _cleanupTask ??= CleanupAsync();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closeRequested = true;
        _cleanupTask ??= CleanupAsync();
        _closedCallback?.Invoke(this);
    }

    private void OnNavigationRequested(string target)
    {
        _ = CloseAndWaitAsync();
    }

    private void OnFullscreenToggled(bool isFullscreen)
    {
        try
        {
            AppWindow?.SetPresenter(isFullscreen
                ? AppWindowPresenterKind.FullScreen
                : AppWindowPresenterKind.Default);
        }
        catch
        {
            // Best effort presenter change.
        }
    }

    private async Task CleanupAsync()
    {
        _playerViewModel.NavigationRequested -= OnNavigationRequested;
        _playerViewModel.FullscreenToggled -= OnFullscreenToggled;

        try
        {
            await _playerViewModel.StopPlaybackAsync();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to stop playback while closing a secondary player window.");
        }

        try
        {
            _playerViewModel.Dispose();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to dispose a secondary player view model.");
        }

        try
        {
            _playerService.Dispose();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to dispose a secondary VLC player service.");
        }
    }
}
