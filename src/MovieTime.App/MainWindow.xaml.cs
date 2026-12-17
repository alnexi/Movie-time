using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core.Streaming;

namespace MovieTime.App;

/// <summary>
/// Main window hosting the cinematic Home, Movies Library, Settings, Movie Details, and Player experiences.
/// Coordinates top-level navigation and fullscreen transitions between views.
/// </summary>
public sealed partial class MainWindow : Window
{
    public HomeViewModel HomeViewModel { get; }
    public MoviesViewModel MoviesViewModel { get; }
    public SettingsViewModel SettingsViewModel { get; }
    public MovieDetailsViewModel MovieDetailsViewModel { get; }
    public TvShowsViewModel TvShowsViewModel { get; }
    public SeriesDetailsViewModel SeriesDetailsViewModel { get; }
    public PlaylistsViewModel PlaylistsViewModel { get; }
    public OnlineStreamingViewModel OnlineStreamingViewModel { get; }
    public PlayerViewModel PlayerViewModel { get; }
    public UpdateNotificationViewModel? UpdateNotificationViewModel { get; }

    private readonly PlaybackWindowRegistry<PlaybackWindow> _playbackWindows = new();
    private readonly System.Collections.Generic.List<System.Threading.Tasks.Task> _playbackWindowCleanupTasks = new();
    private readonly ExternalPlaybackBookmarkStore _externalBookmarkStore = new();
    private readonly MovieTime.Core.Theme.IThemeSettingsService? _themeSettingsService;
    private readonly MiniPlayerWindowController _miniPlayerController;
    private bool _isClosingPlaybackWindows;
    private bool _isWindowActive;
    private bool _isMiniPlayerAlwaysOnTop = true;
    private PlaybackCursorWindowMessageHook? _cursorMessageHook;

    /// <summary>
    /// Legacy alias for backward compatibility.
    /// </summary>
    public HomeViewModel ViewModel => HomeViewModel;

    public MainWindow(
        HomeViewModel homeViewModel,
        MoviesViewModel moviesViewModel,
        SettingsViewModel settingsViewModel,
        MovieDetailsViewModel movieDetailsViewModel,
        TvShowsViewModel tvShowsViewModel,
        SeriesDetailsViewModel seriesDetailsViewModel,
        PlaylistsViewModel playlistsViewModel,
        OnlineStreamingViewModel onlineStreamingViewModel,
        PlayerViewModel playerViewModel,
        MovieTime.App.Common.IDispatcherService? dispatcherService = null,
        UpdateNotificationViewModel? updateNotificationViewModel = null)
    {
        HomeViewModel = homeViewModel ?? throw new ArgumentNullException(nameof(homeViewModel));
        MoviesViewModel = moviesViewModel ?? throw new ArgumentNullException(nameof(moviesViewModel));
        SettingsViewModel = settingsViewModel ?? throw new ArgumentNullException(nameof(settingsViewModel));
        MovieDetailsViewModel = movieDetailsViewModel ?? throw new ArgumentNullException(nameof(movieDetailsViewModel));
        TvShowsViewModel = tvShowsViewModel ?? throw new ArgumentNullException(nameof(tvShowsViewModel));
        SeriesDetailsViewModel = seriesDetailsViewModel ?? throw new ArgumentNullException(nameof(seriesDetailsViewModel));
        PlaylistsViewModel = playlistsViewModel ?? throw new ArgumentNullException(nameof(playlistsViewModel));
        OnlineStreamingViewModel = onlineStreamingViewModel ?? throw new ArgumentNullException(nameof(onlineStreamingViewModel));
        PlayerViewModel = playerViewModel ?? throw new ArgumentNullException(nameof(playerViewModel));
        UpdateNotificationViewModel = updateNotificationViewModel;

        this.InitializeComponent();

        try
        {
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            MainPlayerView.UseCursorWindow(windowHandle);
            _cursorMessageHook = new PlaybackCursorWindowMessageHook(
                windowHandle,
                MainPlayerView.RestoreCursorFromNonClientPointer);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to install the main playback cursor window-message hook.");
        }

        if (this.Content is UIElement rootElement)
        {
            rootElement.KeyDown += OnMainWindowKeyDown;
        }

        if (dispatcherService is MovieTime.App.Services.WinUiDispatcherService winUiDispatcher)
        {
            winUiDispatcher.SetDispatcherQueue(this.DispatcherQueue);
        }

        // Extend content into title bar for seamless edge-to-edge layout
        this.ExtendsContentIntoTitleBar = true;
        Title = MovieTime.Core.AppConstants.ApplicationName;

        // The Floating Mini Player preference applies to every window's mini player. The setting lives in
        // the existing theme settings file, so no new file or dashboard is introduced.
        _themeSettingsService = App.Current?.Services.GetService<MovieTime.Core.Theme.IThemeSettingsService>();
        _isMiniPlayerAlwaysOnTop = _themeSettingsService?.CurrentSettings.MiniPlayerAlwaysOnTop ?? true;

        _miniPlayerController = new MiniPlayerWindowController(
            this,
            () => _isMiniPlayerAlwaysOnTop,
            App.Logger);
        _miniPlayerController.StateChanged += OnMainMiniPlayerStateChanged;
        MainMiniPlayerView.ViewModel = PlayerViewModel;
        MainMiniPlayerView.UseHostWindow(this, _miniPlayerController);
        MainMiniPlayerView.RestoreRequested += OnMainMiniPlayerRestoreRequested;
        MainMiniPlayerView.CloseRequested += OnMainMiniPlayerCloseRequested;
        PlayerViewModel.MiniPlayerRequested += OnMainMiniPlayerRequested;

        if (_themeSettingsService != null)
        {
            _themeSettingsService.SettingsChanged += OnMiniPlayerThemeSettingsChanged;
        }

        try
        {
            this.AppWindow?.Resize(new Windows.Graphics.SizeInt32(1280, 800));
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (System.IO.File.Exists(iconPath))
            {
                this.AppWindow?.SetIcon(iconPath);
            }
        }
        catch
        {
            // Best effort window sizing and icon
        }

        // Subscribe to navigation and playback events
        HomeViewModel.NavigationRequested += OnNavigationRequested;
        HomeViewModel.MediaPlaybackRequested += OnHomeMediaPlaybackRequested;
        MoviesViewModel.NavigationRequested += OnNavigationRequested;
        MoviesViewModel.PlaybackRequested += (filePath, movieId) => NavigateToPlayer(filePath, movieId, null);
        TvShowsViewModel.NavigationRequested += OnNavigationRequested;
        SettingsViewModel.NavigationRequested += OnNavigationRequested;
        MovieDetailsViewModel.NavigationRequested += OnNavigationRequested;
        MovieDetailsViewModel.PlaybackRequested += OnMovieDetailsPlaybackRequested;
        SeriesDetailsViewModel.NavigationRequested += OnNavigationRequested;
        SeriesDetailsViewModel.PlaybackRequested += OnSeriesPlaybackRequested;
        PlaylistsViewModel.NavigationRequested += OnNavigationRequested;
        PlaylistsViewModel.PlaybackRequested += OnPlaylistPlaybackRequested;
        OnlineStreamingViewModel.PlaybackRequested += OnOnlinePlaybackRequested;
        OnlineStreamingViewModel.NavigationRequested += OnNavigationRequested;
        PlayerViewModel.NavigationRequested += OnNavigationRequested;
        PlayerViewModel.FullscreenToggled += OnFullscreenToggled;
        PlayerViewModel.ExternalPlaybackBookmarkCreated += OnExternalPlaybackBookmarkCreated;
        PlayerViewModel.ExternalPlaybackFinished += OnExternalPlaybackFinished;
        _externalBookmarkStore.Changed += UpdateContinueWatchingChip;

        SettingsViewModel.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.IsUpdatesTabSelected) ||
                e.PropertyName == nameof(SettingsViewModel.SelectedTabIndex))
            {
                SyncUpdateBannerContext();
            }
        };

        if (UpdateNotificationViewModel != null)
        {
            UpdateNotificationViewModel.UpdateNowRequested += OnUpdateNowRequested;
        }

        this.Activated += (s, e) =>
        {
            _isWindowActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (PlayerViewModel.IsMiniPlayerActive)
            {
                MainMiniPlayerView.SetPlaybackWindowActive(_isWindowActive);
            }
            else
            {
                MainPlayerView.SetPlaybackWindowActive(_isWindowActive);
            }

            App.Logger?.LogInformation("MainWindow.Activated: WindowActivationState={State}", e.WindowActivationState);
        };
        this.VisibilityChanged += (s, e) => App.Logger?.LogInformation("MainWindow.VisibilityChanged: Visible={Visible}", e.Visible);
        this.Closed += (s, e) =>
        {
            MainPlayerView.SetPlaybackWindowActive(false);
            _cursorMessageHook?.Dispose();
            _cursorMessageHook = null;
            App.Logger?.LogInformation("MainWindow.Closed event fired on MainWindow.");
            PlayerViewModel.ExternalPlaybackBookmarkCreated -= OnExternalPlaybackBookmarkCreated;
            PlayerViewModel.ExternalPlaybackFinished -= OnExternalPlaybackFinished;
            _externalBookmarkStore.Changed -= UpdateContinueWatchingChip;
            _externalBookmarkStore.Clear();
            SettingsViewModel.Dispose();
            OnlineStreamingViewModel.NavigationRequested -= OnNavigationRequested;
            OnlineStreamingViewModel.PlaybackRequested -= OnOnlinePlaybackRequested;
            OnlineStreamingViewModel.Dispose();
            UpdateNotificationViewModel?.Dispose();

            // The main window's mini player goes with it: its window subclass, timers and events are released
            // here so application shutdown leaves no native hook or subscription behind.
            if (_themeSettingsService != null)
            {
                _themeSettingsService.SettingsChanged -= OnMiniPlayerThemeSettingsChanged;
            }

            PlayerViewModel.MiniPlayerRequested -= OnMainMiniPlayerRequested;
            MainMiniPlayerView.RestoreRequested -= OnMainMiniPlayerRestoreRequested;
            MainMiniPlayerView.CloseRequested -= OnMainMiniPlayerCloseRequested;
            _miniPlayerController.StateChanged -= OnMainMiniPlayerStateChanged;
            _miniPlayerController.Dispose();
            MainMiniPlayerView.ReleaseVideoSurface();
        };

        _ = HomeViewModel.InitializeAsync();
    }

    private void OnUpdateNowRequested()
    {
        NavigateToSettings(openUpdatesTab: true);
        _ = SettingsViewModel.StartUpdateWorkflowFromNotificationAsync();
    }

    private void SyncUpdateBannerContext()
    {
        UpdateContinueWatchingChip();
        if (UpdateNotificationViewModel == null) return;
        UpdateNotificationViewModel.IsPlayerActive = MainPlayerView.Visibility == Visibility.Visible;
        UpdateNotificationViewModel.IsOnUpdatesTab =
            MainSettingsView.Visibility == Visibility.Visible &&
            SettingsViewModel.IsUpdatesTabSelected;
    }

    private void OnHomeMediaPlaybackRequested(string filePath, int? movieId, int? episodeId)
    {
        NavigateToPlayer(filePath, movieId, episodeId);
    }

    private void OnMovieDetailsPlaybackRequested(string filePath)
    {
        NavigateToPlayer(filePath, MovieDetailsViewModel.MovieId, null);
    }

    private void OnSeriesPlaybackRequested(string filePath, int episodeId)
    {
        NavigateToPlayer(filePath, null, episodeId);
    }

    private void OnPlaylistPlaybackRequested(string filePath, int? movieId, System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)> queue, int startIndex)
    {
        NavigateToPlayerWithPlaylist(filePath, movieId, queue, startIndex);
    }

    private void OnOnlinePlaybackRequested(OnlineMediaSource source)
    {
        NavigateToOnlinePlayer(source);
    }

    private void OnFullscreenToggled(bool isFullscreen)
    {
        try
        {
            if (isFullscreen)
            {
                this.AppWindow?.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            else
            {
                this.AppWindow?.SetPresenter(AppWindowPresenterKind.Default);
            }
        }
        catch
        {
            // Best effort presenter change
        }
    }

    private void OnNavigationRequested(string target)
    {
        if (target.StartsWith("MovieDetails:", StringComparison.OrdinalIgnoreCase))
        {
            var idPart = target.Substring("MovieDetails:".Length);
            if (int.TryParse(idPart, out int movieId))
            {
                NavigateToMovieDetails(movieId);
                return;
            }
        }
        else if (string.Equals(target, "MovieDetails", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToMovieDetails(null);
            return;
        }

        if (target.StartsWith("SeriesDetails:", StringComparison.OrdinalIgnoreCase))
        {
            var idPart = target.Substring("SeriesDetails:".Length);
            if (int.TryParse(idPart, out int seriesId))
            {
                NavigateToSeriesDetails(seriesId);
                return;
            }
        }
        else if (target.StartsWith("TVShows:", StringComparison.OrdinalIgnoreCase))
        {
            var idPart = target.Substring("TVShows:".Length);
            if (int.TryParse(idPart, out int seriesId))
            {
                NavigateToSeriesDetails(seriesId);
                return;
            }
        }
        else if (string.Equals(target, "SeriesDetails", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSeriesDetails(null);
            return;
        }

        if (string.Equals(target, "Movies", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(target, "Library", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToMovies();
        }
        else if (string.Equals(target, "TV Shows", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(target, "TVShows", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToTvShows();
        }
        else if (string.Equals(target, "Home", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToHome();
        }
        else if (string.Equals(target, "Settings:Updates", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSettings(openUpdatesTab: true);
        }
        else if (string.Equals(target, "MLibrary", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(target, "MediaLibraries", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSettings(openUpdatesTab: false, targetTabIndex: 0);
        }
        else if (string.Equals(target, "Settings", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSettings();
        }
        else if (string.Equals(target, "Playlists", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToPlaylists();
        }
        else if (string.Equals(target, "Online Streaming", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(target, "Online", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToOnlineStreaming();
        }
    }

    private void DismissHomeMenus()
    {
        HomeViewModel.IsNavigationMenuOpen = false;
        HomeViewModel.IsSidebarOpen = false;
    }

    public void NavigateToMovies()
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
        _ = MoviesViewModel.InitializeAsync();
    }

    public void NavigateToTvShows()
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
        _ = TvShowsViewModel.InitializeAsync();
    }

    public void NavigateToHome()
    {
        ExitPlayerMode();
        DismissHomeMenus();
        bool wasAlreadyHome = MainHomeView.Visibility == Visibility.Visible;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainHomeView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();

        HomeViewModel.ActiveCategory = "Home";
        HomeViewModel.ActiveNavigationDestination = "Home";

        if (wasAlreadyHome)
        {
            MainHomeView.ScrollToTop();
        }
        else
        {
            _ = HomeViewModel.InitializeAsync();
        }
    }

    public void NavigateToSettings(bool openUpdatesTab = false, int? targetTabIndex = null)
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Visible;
        if (openUpdatesTab)
        {
            SettingsViewModel.SelectedTabIndex = 2;
        }
        else if (targetTabIndex.HasValue)
        {
            SettingsViewModel.SelectedTabIndex = targetTabIndex.Value;
        }
        SyncUpdateBannerContext();
        _ = SettingsViewModel.InitializeAsync();
    }

    public void NavigateToPlaylists()
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
        _ = PlaylistsViewModel.InitializeAsync();
    }

    public void NavigateToOnlineStreaming()
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
    }

    public void NavigateToMovieDetails(int? movieId)
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
        _ = MovieDetailsViewModel.LoadMovieAsync(movieId);
    }

    public void NavigateToSeriesDetails(int? seriesId)
    {
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Visible;
        SyncUpdateBannerContext();
        _ = SeriesDetailsViewModel.LoadSeriesAsync(seriesId);
    }

    public void NavigateToPlayer(string filePath, int? movieId = null, int? episodeId = null, long startPositionMs = 0)
    {
        if (TryRouteToPlaybackWindow(filePath, movieId, episodeId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _externalBookmarkStore.Remove(filePath, false);
        }

        App.Logger?.LogInformation("NavigateToPlayer start: Collapsing views...");
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;

        App.Logger?.LogInformation("NavigateToPlayer: Setting MainPlayerView.Visibility = Visible...");
        MainPlayerView.Visibility = Visibility.Visible;
        MainPlayerView.SetPlaybackWindowActive(_isWindowActive);
        SyncUpdateBannerContext();
        MainPlayerView.FocusForPlayback();

        App.Logger?.LogInformation("NavigateToPlayer: Calling EnsureVideoSurfaceAttached...");
        MainPlayerView.EnsureVideoSurfaceAttached();

        App.Logger?.LogInformation("NavigateToPlayer: Calling PlayerViewModel.InitializeAsync with episodeId={EpId}...", episodeId);
        _ = PlayerViewModel.InitializeAsync(filePath, movieId, episodeId, startPositionMs);
        App.Logger?.LogInformation("NavigateToPlayer: Finished dispatching InitializeAsync.");
    }

    public void NavigateToOnlinePlayer(OnlineMediaSource source, long startPositionMs = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (TryRouteToOnlinePlaybackWindow(source))
        {
            return;
        }

        _externalBookmarkStore.Remove(source.OriginalUri.AbsoluteUri, true);
        ExitPlayerMode();
        DismissHomeMenus();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
        MainPlayerView.Visibility = Visibility.Visible;
        MainPlayerView.SetPlaybackWindowActive(_isWindowActive);
        SyncUpdateBannerContext();
        MainPlayerView.FocusForPlayback();
        MainPlayerView.EnsureVideoSurfaceAttached();
        _ = PlayerViewModel.InitializeOnlineAsync(source, startPositionMs);
    }

    public void NavigateToPlayerWithPlaylist(string filePath, int? movieId, System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)> queue, int startIndex)
    {
        if (TryRouteToPlaybackWindow(filePath, movieId, null, queue, startIndex))
        {
            return;
        }

        ExitPlayerMode();
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;

        MainPlayerView.Visibility = Visibility.Visible;
        MainPlayerView.SetPlaybackWindowActive(_isWindowActive);
        SyncUpdateBannerContext();
        MainPlayerView.FocusForPlayback();
        MainPlayerView.EnsureVideoSurfaceAttached();

        _ = PlayerViewModel.InitializeWithPlaylistAsync(filePath, movieId, queue, startIndex);
    }

    private bool TryRouteToOnlinePlaybackWindow(OnlineMediaSource source)
    {
        var playbackUrl = source.OriginalUri.AbsoluteUri;
        if (_playbackWindows.TryGet(playbackUrl, out var existingWindow) && existingWindow != null)
        {
            existingWindow.Activate();
            return true;
        }

        if (MainPlayerView.Visibility == Visibility.Visible &&
            !PlayerViewModel.HasError &&
            PlaybackWindowRegistry<PlaybackWindow>.PathsEqual(PlayerViewModel.FilePath, playbackUrl))
        {
            Activate();
            return true;
        }

        bool embeddedPlaybackOpen = MainPlayerView.Visibility == Visibility.Visible &&
            !PlayerViewModel.HasError &&
            !string.IsNullOrWhiteSpace(PlayerViewModel.FilePath);
        if (!embeddedPlaybackOpen && _playbackWindows.Count == 0)
        {
            return false;
        }

        if (!_isClosingPlaybackWindows)
        {
            OpenPlaybackWindow(playbackUrl, null, null, null, 0, source);
        }
        return true;
    }

    private bool TryRouteToPlaybackWindow(
        string filePath,
        int? movieId,
        int? episodeId,
        System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)>? queue = null,
        int startIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        if (_playbackWindows.TryGet(filePath, out var existingWindow) && existingWindow != null)
        {
            existingWindow.Activate();
            return true;
        }

        if (MainPlayerView.Visibility == Visibility.Visible &&
            !PlayerViewModel.HasError &&
            PlaybackWindowRegistry<PlaybackWindow>.PathsEqual(PlayerViewModel.FilePath, filePath))
        {
            Activate();
            return true;
        }

        bool embeddedPlaybackOpen = MainPlayerView.Visibility == Visibility.Visible &&
            !PlayerViewModel.HasError &&
            !string.IsNullOrWhiteSpace(PlayerViewModel.FilePath);
        if (!embeddedPlaybackOpen && _playbackWindows.Count == 0)
        {
            return false;
        }

        if (!_isClosingPlaybackWindows)
        {
            OpenPlaybackWindow(filePath, movieId, episodeId, queue, startIndex);
        }

        return true;
    }

    private void OpenPlaybackWindow(
        string filePath,
        int? movieId,
        int? episodeId,
        System.Collections.Generic.List<(string FilePath, int? MovieId, string Title)>? queue,
        int startIndex,
        OnlineMediaSource? onlineSource = null,
        long startPositionMs = 0)
    {
        VlcPlayerService? playerService = null;
        PlayerViewModel? playerViewModel = null;
        PlaybackWindow? playbackWindow = null;

        try
        {
            var services = App.Current.Services;
            playerService = ActivatorUtilities.CreateInstance<VlcPlayerService>(services);
            // Secondary windows may override HUD appearance without changing the global preference.
            playerViewModel = ActivatorUtilities.CreateInstance<PlayerViewModel>(services, playerService, true);
            playerViewModel.ExternalPlaybackBookmarkCreated += OnExternalPlaybackBookmarkCreated;
            playerViewModel.ExternalPlaybackFinished += OnExternalPlaybackFinished;
            playbackWindow = new PlaybackWindow(
                filePath,
                playerViewModel,
                playerService,
                OnPlaybackWindowClosed,
                () => _isMiniPlayerAlwaysOnTop);

            if (!_playbackWindows.TryAdd(filePath, playbackWindow))
            {
                _ = playbackWindow.CloseAndWaitAsync();
                if (_playbackWindows.TryGet(filePath, out var existingWindow) && existingWindow != null)
                {
                    existingWindow.Activate();
                }
                return;
            }

            playbackWindow.Activate();
            if (onlineSource == null)
            {
                playbackWindow.StartPlayback(filePath, movieId, episodeId, queue, startIndex, startPositionMs);
            }
            else
            {
                playbackWindow.StartOnlinePlayback(onlineSource, startPositionMs);
            }
        }
        catch (Exception ex)
        {
            if (onlineSource == null)
                App.Logger?.LogError(ex, "Failed to open a secondary playback window for '{Path}'.", filePath);
            else
                App.Logger?.LogWarning("Failed to open a secondary online playback window ({FailureType}).", ex.GetType().Name);
            if (playbackWindow != null)
            {
                _playbackWindows.Remove(filePath, playbackWindow);
                _ = playbackWindow.CloseAndWaitAsync();
            }
            else
            {
                playerViewModel?.Dispose();
                playerService?.Dispose();
            }
        }
    }

    // ================= FLOATING MINI PLAYER (embedded player) =================

    /// <summary>
    /// Handles the embedded player's request to enter or leave its Floating Mini Player. The window applies
    /// the change, then reports the result back so the view model's state always matches the screen.
    /// Playback is untouched: the existing VideoView simply moves into the mini player's view.
    /// </summary>
    private void OnMainMiniPlayerRequested(bool enterMiniPlayer)
    {
        if (enterMiniPlayer)
        {
            if (_miniPlayerController.IsActive)
            {
                PlayerViewModel.ApplyMiniPlayerState(true);
                return;
            }

            if (!MainMiniPlayerView.AdoptVideoSurface(MainPlayerView.VideoSurface) ||
                !_miniPlayerController.Enter(PlayerViewModel.AspectRatioForMiniPlayer))
            {
                // The window could not float, so the surface goes back and the normal player stays.
                MainPlayerView.RestoreVideoSurface(MainMiniPlayerView.ReleaseVideoSurface());
                PlayerViewModel.ApplyMiniPlayerState(false);
            }

            return;
        }

        if (_miniPlayerController.Exit())
        {
            MainPlayerView.RestoreVideoSurface(MainMiniPlayerView.ReleaseVideoSurface());
        }
    }

    private void OnMainMiniPlayerStateChanged(bool isActive)
    {
        try
        {
            MainMiniPlayerView.SetMiniPlayerActive(isActive);
            MainMiniPlayerView.ApplyHudAppearance(PlayerViewModel.HudAppearance);

            if (isActive)
            {
                // The floating window keeps only the mini player, so the rest of River's chrome is hidden
                // for the duration and every view is restored afterwards.
                this.ExtendsContentIntoTitleBar = false;
                HideAllViewsForMiniPlayer();
                MainPlayerView.Visibility = Visibility.Collapsed;
                MainPlayerView.SetPlaybackWindowActive(false);
                MainMiniPlayerView.Visibility = Visibility.Visible;
                MainMiniPlayerView.SetPlaybackWindowActive(_isWindowActive);
                MainMiniPlayerView.FocusForPlayback();
            }
            else
            {
                MainMiniPlayerView.Visibility = Visibility.Collapsed;
                MainMiniPlayerView.SetPlaybackWindowActive(false);
                this.ExtendsContentIntoTitleBar = true;
                MainPlayerView.Visibility = Visibility.Visible;
                MainPlayerView.SetPlaybackWindowActive(_isWindowActive);
                MainPlayerView.FocusForPlayback();
            }

            PlayerViewModel.ApplyMiniPlayerState(isActive);
            PlayerViewModel.TriggerInteraction();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to switch the main window to its mini player presentation.");
        }
    }

    private void HideAllViewsForMiniPlayer()
    {
        MainHomeView.Visibility = Visibility.Collapsed;
        MainMoviesView.Visibility = Visibility.Collapsed;
        MainSettingsView.Visibility = Visibility.Collapsed;
        MainMovieDetailsView.Visibility = Visibility.Collapsed;
        MainTvShowsView.Visibility = Visibility.Collapsed;
        MainSeriesDetailsView.Visibility = Visibility.Collapsed;
        MainPlaylistsView.Visibility = Visibility.Collapsed;
        MainOnlineStreamingView.Visibility = Visibility.Collapsed;
    }

    private void OnMainMiniPlayerRestoreRequested()
    {
        PlayerViewModel.ExitMiniPlayer();
    }

    /// <summary>
    /// Closing from the mini player follows the normal player's own close behaviour: the same back
    /// navigation stops playback and saves Continue Watching, so nothing is lost.
    /// </summary>
    private void OnMainMiniPlayerCloseRequested()
    {
        PlayerViewModel.BackCommand.Execute(null);
    }

    private void OnMiniPlayerThemeSettingsChanged(MovieTime.Core.Theme.ThemeSettings settings)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var alwaysOnTop = settings.MiniPlayerAlwaysOnTop;
            if (_isMiniPlayerAlwaysOnTop == alwaysOnTop)
            {
                return;
            }

            _isMiniPlayerAlwaysOnTop = alwaysOnTop;
            _miniPlayerController.ApplyAlwaysOnTop(alwaysOnTop);

            foreach (var playbackWindow in _playbackWindows.Snapshot())
            {
                playbackWindow.ApplyMiniPlayerAlwaysOnTop(alwaysOnTop);
            }
        });
    }

    private void OnPlaybackWindowClosed(PlaybackWindow playbackWindow)
    {
        playbackWindow.PlayerViewModel.ExternalPlaybackBookmarkCreated -= OnExternalPlaybackBookmarkCreated;
        playbackWindow.PlayerViewModel.ExternalPlaybackFinished -= OnExternalPlaybackFinished;
        _playbackWindows.Remove(playbackWindow.FilePath, playbackWindow);
        var cleanupTask = playbackWindow.CleanupTask;
        _playbackWindowCleanupTasks.Add(cleanupTask);
        _ = cleanupTask.ContinueWith(_ =>
        {
            DispatcherQueue.TryEnqueue(() => _playbackWindowCleanupTasks.Remove(cleanupTask));
        }, System.Threading.Tasks.TaskScheduler.Default);
        DispatcherQueue.TryEnqueue(UpdateContinueWatchingChip);
    }

    public async System.Threading.Tasks.Task ClosePlaybackWindowsAsync()
    {
        _isClosingPlaybackWindows = true;
        foreach (var playbackWindow in _playbackWindows.Snapshot())
        {
            try
            {
                await playbackWindow.CloseAndWaitAsync();
            }
            catch (Exception ex)
            {
                App.Logger?.LogWarning(ex, "Failed to close a secondary playback window during application shutdown.");
            }
        }

        var pendingCleanupTasks = _playbackWindowCleanupTasks.ToArray();
        if (pendingCleanupTasks.Length > 0)
        {
            try
            {
                await System.Threading.Tasks.Task.WhenAll(pendingCleanupTasks);
            }
            catch (Exception ex)
            {
                App.Logger?.LogWarning(ex, "Failed while waiting for secondary player cleanup during application shutdown.");
            }
        }
    }

    private void OnMainWindowKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (MainHomeView.Visibility == Visibility.Visible &&
            !e.Handled &&
            e.Key == Windows.System.VirtualKey.Escape &&
            HomeViewModel.IsNavigationMenuOpen)
        {
            HomeViewModel.IsNavigationMenuOpen = false;
            e.Handled = true;
            return;
        }

        if (MainPlayerView.Visibility == Visibility.Visible && !e.Handled)
        {
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(this.Content.XamlRoot);
            if (focused is Microsoft.UI.Xaml.Controls.TextBox ||
                focused is Microsoft.UI.Xaml.Controls.AutoSuggestBox ||
                focused is Microsoft.UI.Xaml.Controls.PasswordBox ||
                focused is Microsoft.UI.Xaml.Controls.RichEditBox)
            {
                return;
            }

            MainPlayerView.HandlePlaybackKey(e);
        }
    }

    private void OnExternalPlaybackBookmarkCreated(ExternalPlaybackBookmark bookmark)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _externalBookmarkStore.Offer(bookmark);
            UpdateContinueWatchingChip();
        });
    }

    private void OnExternalPlaybackFinished(string source, bool isOnline)
    {
        DispatcherQueue.TryEnqueue(() => _externalBookmarkStore.Remove(source, isOnline));
    }

    private void UpdateContinueWatchingChip()
    {
        if (ContinueWatchingChip == null) return;

        var bookmark = _externalBookmarkStore.Current;
        bool anyPlayerVisible = MainPlayerView.Visibility == Visibility.Visible || _playbackWindows.Count > 0;
        if (bookmark == null || anyPlayerVisible)
        {
            ContinueWatchingChip.Visibility = Visibility.Collapsed;
            return;
        }

        if (!bookmark.IsOnline && !System.IO.File.Exists(bookmark.Source))
        {
            _externalBookmarkStore.Remove(bookmark.Source, false);
            return;
        }

        ContinueWatchingTitleText.Text = bookmark.Title;
        var position = TimeSpan.FromMilliseconds(bookmark.PositionMs);
        ContinueWatchingTimeText.Text = bookmark.IsOnline
            ? $"Resume online · {FormatBookmarkTime(position)}"
            : $"Resume · {FormatBookmarkTime(position)}";
        ContinueWatchingChip.Visibility = Visibility.Visible;
    }

    private static string FormatBookmarkTime(TimeSpan position) =>
        position.TotalHours >= 1
            ? $"{(int)position.TotalHours}:{position.Minutes:00}:{position.Seconds:00}"
            : $"{position.Minutes}:{position.Seconds:00}";

    private void OnContinueWatchingResumeClicked(object sender, RoutedEventArgs e)
    {
        var bookmark = _externalBookmarkStore.Current;
        if (bookmark == null) return;

        _externalBookmarkStore.Remove(bookmark.Source, bookmark.IsOnline);

        if (bookmark.IsOnline)
        {
            if (!Uri.TryCreate(bookmark.Source, UriKind.Absolute, out var uri))
            {
                return;
            }

            var mediaService = App.Current.Services.GetService<IOnlineMediaService>();
            if (mediaService == null) return;

            _ = ResumeOnlineBookmarkAsync(mediaService, uri, bookmark.PositionMs);
            return;
        }

        if (!System.IO.File.Exists(bookmark.Source))
        {
            App.Logger?.LogInformation("Continue Watching video is no longer available; removing the chip.");
            UpdateContinueWatchingChip();
            return;
        }

        NavigateToPlayer(bookmark.Source, null, null, bookmark.PositionMs);
    }

    private async System.Threading.Tasks.Task ResumeOnlineBookmarkAsync(IOnlineMediaService mediaService, Uri originalUri, long positionMs)
    {
        try
        {
            var source = await mediaService.ResolveAsync(originalUri).ConfigureAwait(false);
            DispatcherQueue.TryEnqueue(() => NavigateToOnlinePlayer(source, positionMs));
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "The saved online video could not be resolved again; removing the chip.");
            DispatcherQueue.TryEnqueue(UpdateContinueWatchingChip);
        }
    }

    private void OnContinueWatchingDismissClicked(object sender, RoutedEventArgs e)
    {
        var bookmark = _externalBookmarkStore.Current;
        if (bookmark != null)
        {
            _externalBookmarkStore.Remove(bookmark.Source, bookmark.IsOnline);
        }
    }

    private void ExitPlayerMode()
    {
        if (MainPlayerView.Visibility == Visibility.Visible)
        {
            // A floating mini player belongs to playback, so leaving the player returns it to the normal
            // presentation before playback is stopped.
            if (PlayerViewModel.IsMiniPlayerActive)
            {
                PlayerViewModel.ExitMiniPlayer();
            }

            _ = PlayerViewModel.StopPlaybackAsync();
            MainPlayerView.Visibility = Visibility.Collapsed;
            SyncUpdateBannerContext();
        }

        if (PlayerViewModel.IsFullscreen)
        {
            OnFullscreenToggled(false);
        }
    }
}
