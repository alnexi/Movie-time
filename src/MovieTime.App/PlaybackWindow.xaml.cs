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
using MovieTime.Core.Theme;

namespace MovieTime.App;

/// <summary>
/// A native playback window with an isolated LibVLC service and player view model.
/// </summary>
/// <remarks>
/// The window presents one playback session in two forms: the normal player, and the Floating Mini Player.
/// Both are views over the same <see cref="PlayerViewModel"/> and the same LibVLC surface, so switching
/// between them never creates a second session, restarts the video, resets the position, interrupts the
/// audio, or loses the selected tracks, the playback speed or the volume.
/// </remarks>
public sealed partial class PlaybackWindow : Window
{
    private readonly PlayerViewModel _playerViewModel;
    private readonly VlcPlayerService _playerService;
    private readonly Action<PlaybackWindow>? _closedCallback;
    private readonly MiniPlayerWindowController _miniPlayerController;
    private readonly Func<bool>? _alwaysOnTopProvider;
    private Task? _cleanupTask;
    private bool _closeRequested;
    private PlaybackCursorWindowMessageHook? _cursorMessageHook;
    private bool _isWindowActive;

    public string FilePath { get; }
    public PlayerViewModel PlayerViewModel => _playerViewModel;
    public Task CleanupTask => _cleanupTask ?? Task.CompletedTask;

    /// <summary>True while this window's video is presented in its floating mini player.</summary>
    public bool IsMiniPlayerActive => _miniPlayerController.IsActive;

    public PlaybackWindow(
        string filePath,
        PlayerViewModel playerViewModel,
        VlcPlayerService playerService,
        Action<PlaybackWindow>? closedCallback = null,
        Func<bool>? miniPlayerAlwaysOnTopProvider = null)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _playerViewModel = playerViewModel ?? throw new ArgumentNullException(nameof(playerViewModel));
        _playerService = playerService ?? throw new ArgumentNullException(nameof(playerService));
        _closedCallback = closedCallback;
        _alwaysOnTopProvider = miniPlayerAlwaysOnTopProvider;

        InitializeComponent();
        PlaybackPlayerView.ViewModel = _playerViewModel;
        PlaybackPlayerView.UsePlayerService(_playerService);
        PlaybackPlayerView.UseSecondaryWindowLayout();

        PlaybackMiniPlayerView.ViewModel = _playerViewModel;

        _miniPlayerController = new MiniPlayerWindowController(this, _alwaysOnTopProvider, App.Logger);
        _miniPlayerController.StateChanged += OnMiniPlayerStateChanged;
        PlaybackMiniPlayerView.UseHostWindow(this, _miniPlayerController);
        PlaybackMiniPlayerView.RestoreRequested += OnMiniPlayerRestoreRequested;
        PlaybackMiniPlayerView.CloseRequested += OnMiniPlayerCloseRequested;
        _playerViewModel.MiniPlayerRequested += OnMiniPlayerRequested;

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

    /// <summary>
    /// Re-applies the always-on-top preference to a floating mini player, so a change made in Settings
    /// takes effect immediately in every open window.
    /// </summary>
    public void ApplyMiniPlayerAlwaysOnTop(bool alwaysOnTop)
    {
        _miniPlayerController.ApplyAlwaysOnTop(alwaysOnTop);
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

    // ================= FLOATING MINI PLAYER =================

    /// <summary>
    /// Handles the view model's request to change presentation. The view model's state is only updated
    /// after the window has actually applied the change, and reverted when it could not, so the reported
    /// state always matches what is on screen.
    /// </summary>
    private void OnMiniPlayerRequested(bool enterMiniPlayer)
    {
        if (enterMiniPlayer)
        {
            if (_miniPlayerController.IsActive)
            {
                _playerViewModel.ApplyMiniPlayerState(true);
                return;
            }

            if (!PlaybackMiniPlayerView.AdoptVideoSurface(PlaybackPlayerView.VideoSurface) ||
                !_miniPlayerController.Enter(_playerViewModel.AspectRatioForMiniPlayer))
            {
                // The window could not float, so the surface goes back and the normal player stays.
                PlaybackPlayerView.RestoreVideoSurface(PlaybackMiniPlayerView.ReleaseVideoSurface());
                _playerViewModel.ApplyMiniPlayerState(false);
            }

            return;
        }

        if (_miniPlayerController.Exit())
        {
            PlaybackPlayerView.RestoreVideoSurface(PlaybackMiniPlayerView.ReleaseVideoSurface());
        }
    }

    private void OnMiniPlayerStateChanged(bool isActive)
    {
        try
        {
            PlaybackMiniPlayerView.SetMiniPlayerActive(isActive);

            // Keep the Mini Player's surfaces on the same appearance as the normal player.
            PlaybackMiniPlayerView.ApplyHudAppearance(_playerViewModel.HudAppearance);

            if (isActive)
            {
                PlaybackPlayerView.Visibility = Visibility.Collapsed;
                PlaybackMiniPlayerView.Visibility = Visibility.Visible;
                PlaybackMiniPlayerView.SetPlaybackWindowActive(_isWindowActive);
                PlaybackMiniPlayerView.FocusForPlayback();
            }
            else
            {
                PlaybackMiniPlayerView.Visibility = Visibility.Collapsed;
                PlaybackMiniPlayerView.SetPlaybackWindowActive(false);
                PlaybackPlayerView.Visibility = Visibility.Visible;
                PlaybackPlayerView.SetPlaybackWindowActive(_isWindowActive);
                PlaybackPlayerView.FocusForPlayback();
            }

            // The window has applied the change, so the view model can report it truthfully.
            _playerViewModel.ApplyMiniPlayerState(isActive);
            _playerViewModel.TriggerInteraction();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to switch the playback window presentation.");
        }
    }

    private void OnMiniPlayerRestoreRequested()
    {
        _playerViewModel.ExitMiniPlayer();
    }

    /// <summary>
    /// Closing from the mini player follows the normal player's close behaviour: the playback is stopped
    /// through the same cleanup path, so Continue Watching is saved exactly as it is from the full player.
    /// </summary>
    private void OnMiniPlayerCloseRequested()
    {
        _ = CloseAndWaitAsync();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _isWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;

        if (_miniPlayerController.IsActive)
        {
            PlaybackMiniPlayerView.SetPlaybackWindowActive(_isWindowActive);
        }
        else
        {
            PlaybackPlayerView.SetPlaybackWindowActive(_isWindowActive);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closeRequested = true;

        PlaybackPlayerView.SetPlaybackWindowActive(false);
        PlaybackMiniPlayerView.SetPlaybackWindowActive(false);

        _miniPlayerController.StateChanged -= OnMiniPlayerStateChanged;
        _miniPlayerController.Dispose();
        PlaybackMiniPlayerView.RestoreRequested -= OnMiniPlayerRestoreRequested;
        PlaybackMiniPlayerView.CloseRequested -= OnMiniPlayerCloseRequested;
        _playerViewModel.MiniPlayerRequested -= OnMiniPlayerRequested;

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
        // Fullscreen belongs to the normal player; a floating mini player has its own compact bounds and
        // never becomes a fullscreen window.
        if (_miniPlayerController.IsActive)
        {
            return;
        }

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