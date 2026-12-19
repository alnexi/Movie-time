using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core.Streaming;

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
    private PlaybackCursorWindowMessageHook? _cursorMessageHook;

    public string FilePath { get; }
    public PlayerViewModel PlayerViewModel => _playerViewModel;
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
        PlaybackPlayerView.UseSecondaryWindowLayout();

        try
        {
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            PlaybackPlayerView.UseCursorWindow(windowHandle);
            _cursorMessageHook = new PlaybackCursorWindowMessageHook(
                windowHandle,
                PlaybackPlayerView.RestoreCursorFromNonClientPointer);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to install the playback cursor window-message hook.");
        }

        // Attach the surface before any media is opened so the player waits for this window's
        // Direct3D11 swap chain instead of creating a LibVLC instance that opens its own output
        // window. The main window attaches through the same call before InitializeAsync runs.
        PlaybackPlayerView.EnsureVideoSurfaceAttached();

        _playerViewModel.NavigationRequested += OnNavigationRequested;
        _playerViewModel.FullscreenToggled += OnFullscreenToggled;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        Title = MovieTime.Core.Streaming.OnlineAddressPolicy.TryParse(filePath, out _) ? "River — Online Streaming" : Path.GetFileNameWithoutExtension(filePath);
        ApplyDarkTitleBar();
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

    /// <summary>
    /// Colors the native title bar to match the player's black surface. The caption buttons stay
    /// system-drawn, so minimize, maximize/restore, and close keep working.
    /// </summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            // Title bar colors are only honored where customization is supported (Windows 11).
            if (AppWindow == null || !AppWindowTitleBar.IsCustomizationSupported())
            {
                return;
            }

            var black = Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
            var white = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            var muted = Windows.UI.Color.FromArgb(0xFF, 0x8E, 0x8E, 0x93);
            var hover = Windows.UI.Color.FromArgb(0xFF, 0x30, 0x30, 0x30);
            var pressed = Windows.UI.Color.FromArgb(0xFF, 0x40, 0x40, 0x40);

            var titleBar = AppWindow.TitleBar;
            titleBar.BackgroundColor = black;
            titleBar.ForegroundColor = white;
            titleBar.ButtonBackgroundColor = black;
            titleBar.ButtonForegroundColor = white;
            titleBar.ButtonHoverBackgroundColor = hover;
            titleBar.ButtonHoverForegroundColor = white;
            titleBar.ButtonPressedBackgroundColor = pressed;
            titleBar.ButtonPressedForegroundColor = white;
            titleBar.InactiveBackgroundColor = black;
            titleBar.InactiveForegroundColor = muted;
            titleBar.ButtonInactiveBackgroundColor = black;
            titleBar.ButtonInactiveForegroundColor = muted;
        }
        catch
        {
            // Best effort: the default title bar remains usable if customization fails.
        }
    }

    public void StartPlayback(
        string filePath,
        int? movieId = null,
        int? episodeId = null,
        System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)>? queue = null,
        int startIndex = 0,
        long startPositionMs = 0)
    {
        if (queue == null)
        {
            _ = _playerViewModel.InitializeAsync(filePath, movieId, episodeId, startPositionMs);
        }
        else
        {
            _ = _playerViewModel.InitializeWithPlaylistAsync(filePath, movieId, queue, startIndex);
        }
    }

    public void StartOnlinePlayback(OnlineMediaSource source, long startPositionMs = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        Title = string.IsNullOrWhiteSpace(source.Title) ? source.OriginalUri.Host : source.Title;
        _ = _playerViewModel.InitializeOnlineAsync(source, startPositionMs);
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

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        PlaybackPlayerView.SetPlaybackWindowActive(args.WindowActivationState != WindowActivationState.Deactivated);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closeRequested = true;
        PlaybackPlayerView.SetPlaybackWindowActive(false);
        _cursorMessageHook?.Dispose();
        _cursorMessageHook = null;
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
        Activated -= OnWindowActivated;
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
