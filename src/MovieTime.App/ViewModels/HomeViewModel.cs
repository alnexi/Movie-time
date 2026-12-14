using MovieTime.Core.Library.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.Core.Artwork;
using MovieTime.Core.Database;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Entities;
using MovieTime.Core.Library;

namespace MovieTime.App.ViewModels;

/// <summary>
/// Main ViewModel for the Home experience.
/// Orchestrates dynamic rotating hero billboard showcase, horizontal content rows, floating acrylic sidebar,
/// silent hover micro-previews, genuine artwork pipeline synchronization, and local media playback.
/// </summary>
public sealed class HomeViewModel : ObservableObject, IDisposable
{
    private readonly IDatabaseService _databaseService;
    private readonly IMovieRepository _movieRepository;
    private readonly ISeriesRepository _seriesRepository;
    private readonly ISeasonRepository _seasonRepository;
    private readonly IEpisodeRepository _episodeRepository;
    private readonly IMediaFileRepository _mediaFileRepository;
    private readonly IScanRootService _scanRootService;
    private readonly ILibraryImportService _importService;
    private readonly IArtworkPipelineService? _artworkPipelineService;
    private readonly IHoverPreviewService? _hoverPreviewService;
    private readonly IArtworkStorageService? _artworkStorageService;
    private readonly IDispatcherService? _dispatcher;
    private readonly ILibraryExclusionRepository? _exclusionRepository;
    private readonly ILogger<HomeViewModel> _logger;

    private readonly List<HeroBannerItemViewModel> _heroItems = new();
    private readonly List<int> _heroMovieIdSequence = new();
    private readonly System.Timers.Timer _heroRotationTimer;
    private int _currentHeroIndex;
    private bool _isRotationPaused;
    private bool _isDisposed;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private HeroBannerViewModel _hero = new();
    private bool _isSidebarOpen;
    private bool _isLibraryEmpty = true;
    private bool _hasActualLibraryData;
    private string _searchText = string.Empty;
    private string _currentTimeText = DateTime.Now.ToString("h:mm tt");
    private string _activeCategory = "Home";
    private int _heroDotIndex = 0;

    public event Action<string>? NavigationRequested;
    public event Action<string, int?>? PlaybackRequested;
    public event Action<string, int?, int?>? MediaPlaybackRequested;

    private void RaisePlaybackRequested(string filePath, int? movieId, int? episodeId = null)
    {
        PlaybackRequested?.Invoke(filePath, movieId);
        MediaPlaybackRequested?.Invoke(filePath, movieId, episodeId);
    }

    public HeroBannerViewModel Hero
    {
        get => _hero;
        set => SetProperty(ref _hero, value);
    }

    public int HeroDotIndex
    {
        get => _heroDotIndex;
        set => SetProperty(ref _heroDotIndex, value);
    }

    public bool IsSidebarOpen
    {
        get => _isSidebarOpen;
        set => SetProperty(ref _isSidebarOpen, value);
    }

    public bool IsLibraryEmpty
    {
        get => _isLibraryEmpty;
        set => SetProperty(ref _isLibraryEmpty, value);
    }

    public bool HasActualLibraryData
    {
        get => _hasActualLibraryData;
        set => SetProperty(ref _hasActualLibraryData, value);
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string CurrentTimeText
    {
        get => _currentTimeText;
        set => SetProperty(ref _currentTimeText, value);
    }

    public string ActiveCategory
    {
        get => _activeCategory;
        set => SetProperty(ref _activeCategory, value);
    }

    public IReadOnlyList<HeroBannerItemViewModel> HeroItems => _heroItems;
    public int CurrentHeroIndex => _currentHeroIndex;
    public bool IsRotationPaused => _isRotationPaused;

    public ObservableCollection<MediaRowViewModel> Rows { get; } = new();
    public ObservableCollection<SidebarItemViewModel> SidebarItems { get; } = new();

    private bool _isNavigationMenuOpen;
    private string _activeNavigationDestination = "Home";

    /// <summary>
    /// Gets or sets whether the floating top-left navigation dropdown menu is open.
    /// </summary>
    public bool IsNavigationMenuOpen
    {
        get => _isNavigationMenuOpen;
        set => SetProperty(ref _isNavigationMenuOpen, value);
    }

    /// <summary>
    /// Gets or sets the canonical destination highlighted as active inside the floating navigation menu.
    /// </summary>
    public string ActiveNavigationDestination
    {
        get => _activeNavigationDestination;
        set => SetProperty(ref _activeNavigationDestination, value);
    }

    public ICommand ToggleNavigationMenuCommand { get; }
    public ICommand OpenNavigationMenuCommand { get; }
    public ICommand CloseNavigationMenuCommand { get; }
    public ICommand NavigateMenuDestinationCommand { get; }
    public ICommand ToggleSidebarCommand { get; }
    public ICommand OpenSidebarCommand { get; }
    public ICommand CloseSidebarCommand { get; }
    public ICommand NavigateHomeCommand { get; }
    public ICommand RefreshLibraryCommand { get; }
    public ICommand SelectCategoryCommand { get; }
    public ICommand ManageLibrariesCommand { get; }

    public HomeViewModel(
        IDatabaseService databaseService,
        IMovieRepository movieRepository,
        ISeriesRepository seriesRepository,
        ISeasonRepository seasonRepository,
        IEpisodeRepository episodeRepository,
        IMediaFileRepository mediaFileRepository,
        IScanRootService scanRootService,
        ILibraryImportService importService,
        ILogger<HomeViewModel>? logger = null)
        : this(
            databaseService,
            movieRepository,
            seriesRepository,
            seasonRepository,
            episodeRepository,
            mediaFileRepository,
            scanRootService,
            importService,
            null,
            null,
            null,
            null,
            null,
            logger)
    {
    }

    public HomeViewModel(
        IDatabaseService databaseService,
        IMovieRepository movieRepository,
        ISeriesRepository seriesRepository,
        ISeasonRepository seasonRepository,
        IEpisodeRepository episodeRepository,
        IMediaFileRepository mediaFileRepository,
        IScanRootService scanRootService,
        ILibraryImportService importService,
        IArtworkPipelineService? artworkPipelineService,
        IDispatcherService? dispatcher = null,
        ILogger<HomeViewModel>? logger = null)
        : this(
            databaseService,
            movieRepository,
            seriesRepository,
            seasonRepository,
            episodeRepository,
            mediaFileRepository,
            scanRootService,
            importService,
            artworkPipelineService,
            null,
            null,
            dispatcher,
            null,
            logger)
    {
    }

    public HomeViewModel(
        IDatabaseService databaseService,
        IMovieRepository movieRepository,
        ISeriesRepository seriesRepository,
        ISeasonRepository seasonRepository,
        IEpisodeRepository episodeRepository,
        IMediaFileRepository mediaFileRepository,
        IScanRootService scanRootService,
        ILibraryImportService importService,
        IArtworkPipelineService? artworkPipelineService,
        IHoverPreviewService? hoverPreviewService,
        IArtworkStorageService? artworkStorageService,
        IDispatcherService? dispatcher,
        ILogger<HomeViewModel>? logger)
        : this(
            databaseService,
            movieRepository,
            seriesRepository,
            seasonRepository,
            episodeRepository,
            mediaFileRepository,
            scanRootService,
            importService,
            artworkPipelineService,
            hoverPreviewService,
            artworkStorageService,
            dispatcher,
            null,
            logger)
    {
    }

    public HomeViewModel(
        IDatabaseService databaseService,
        IMovieRepository movieRepository,
        ISeriesRepository seriesRepository,
        ISeasonRepository seasonRepository,
        IEpisodeRepository episodeRepository,
        IMediaFileRepository mediaFileRepository,
        IScanRootService scanRootService,
        ILibraryImportService importService,
        IArtworkPipelineService? artworkPipelineService,
        IHoverPreviewService? hoverPreviewService,
        IArtworkStorageService? artworkStorageService,
        IDispatcherService? dispatcher = null,
        ILibraryExclusionRepository? exclusionRepository = null,
        ILogger<HomeViewModel>? logger = null)
    {
        _databaseService = databaseService ?? throw new ArgumentNullException(nameof(databaseService));
        _movieRepository = movieRepository ?? throw new ArgumentNullException(nameof(movieRepository));
        _seriesRepository = seriesRepository ?? throw new ArgumentNullException(nameof(seriesRepository));
        _seasonRepository = seasonRepository ?? throw new ArgumentNullException(nameof(seasonRepository));
        _episodeRepository = episodeRepository ?? throw new ArgumentNullException(nameof(episodeRepository));
        _mediaFileRepository = mediaFileRepository ?? throw new ArgumentNullException(nameof(mediaFileRepository));
        _scanRootService = scanRootService ?? throw new ArgumentNullException(nameof(scanRootService));
        _importService = importService ?? throw new ArgumentNullException(nameof(importService));
        _artworkPipelineService = artworkPipelineService;
        _hoverPreviewService = hoverPreviewService;
        _artworkStorageService = artworkStorageService;
        _dispatcher = dispatcher;
        _exclusionRepository = exclusionRepository;
        _logger = logger ?? NullLogger<HomeViewModel>.Instance;

        if (_artworkPipelineService != null)
        {
            _artworkPipelineService.ArtworkUpdated += OnArtworkUpdated;
        }

        _importService.ImportCompleted += OnImportCompleted;

        // Initialize 7.5s rotation timer for hero billboard
        _heroRotationTimer = new System.Timers.Timer(7500) { AutoReset = true };
        _heroRotationTimer.Elapsed += OnHeroRotationTimerElapsed;

        ToggleNavigationMenuCommand = new RelayCommand(() => IsNavigationMenuOpen = !IsNavigationMenuOpen);
        OpenNavigationMenuCommand = new RelayCommand(() => IsNavigationMenuOpen = true);
        CloseNavigationMenuCommand = new RelayCommand(() => IsNavigationMenuOpen = false);
        NavigateMenuDestinationCommand = new RelayCommand<string>(NavigateToDestination);
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarOpen = !IsSidebarOpen);
        OpenSidebarCommand = new RelayCommand(() => IsSidebarOpen = true);
        CloseSidebarCommand = new RelayCommand(() => IsSidebarOpen = false);
        NavigateHomeCommand = new RelayCommand(OnNavigateHome);
        RefreshLibraryCommand = new AsyncRelayCommand(RefreshLibraryAsync);
        SelectCategoryCommand = new RelayCommand<string>(OnSelectCategory);
        ManageLibrariesCommand = new RelayCommand(() => OnSelectCategory("Settings"));

        InitializeSidebarItems();
        SetupEmptyLibraryState();
    }

    private void OnImportCompleted(object? sender, LibraryImportResult e)
    {
        // A sync that changed nothing leaves the library as shown; skip the full reload
        if (!e.HasLibraryChanges)
        {
            return;
        }

        RunOnUi(() =>
        {
            _ = InitializeAsync();
        });
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(action);
        }
        else
        {
            action();
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_dispatcher == null)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource();
        _dispatcher.RunOnUi(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private void OnArtworkUpdated(int movieId, string? posterPath, string? backdropPath)
    {
        void Update()
        {
            // Update backdrop on hero if active or in items
            for (int i = 0; i < _heroItems.Count; i++)
            {
                if (_heroItems[i].MovieId == movieId)
                {
                    _heroItems[i].BackdropPath = backdropPath ?? posterPath;
                }
            }

            if (Hero.TargetMovieId == movieId)
            {
                Hero.BackdropPath = backdropPath ?? posterPath;
            }

            // Update matching cards in all content rows
            foreach (var row in Rows)
            {
                var card = row.Items.FirstOrDefault(c => c.IsMovie && (c.MovieId == movieId || c.Id == movieId));
                if (card != null)
                {
                    card.UpdateArtwork(posterPath, backdropPath);
                }
            }
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Update);
        }
        else
        {
            Update();
        }
    }

    private void InitializeSidebarItems()
    {
        SidebarItems.Clear();

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Search",
            IconGlyph = "\uE721",
            Command = new RelayCommand(() => OnSelectCategory("Search"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Home",
            IconGlyph = "\uE80F",
            IsSelected = true,
            Command = new RelayCommand(() => OnSelectCategory("Home"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Movies",
            IconGlyph = "\uE714",
            Command = new RelayCommand(() => OnSelectCategory("Movies"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "TV Shows",
            IconGlyph = "\uE7F4",
            Command = new RelayCommand(() => OnSelectCategory("TV Shows"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Playlists",
            IconGlyph = "\uE8D6",
            Command = new RelayCommand(() => OnSelectCategory("Playlists"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Library",
            IconGlyph = "\uE838",
            Command = new RelayCommand(() => OnSelectCategory("Library"))
        });

        SidebarItems.Add(new SidebarItemViewModel
        {
            Title = "Settings",
            IconGlyph = "\uE713",
            Command = new RelayCommand(() => OnSelectCategory("Settings"))
        });
    }

    public void OnNavigateHome()
    {
        IsSidebarOpen = false;
        IsNavigationMenuOpen = false;
        ActiveCategory = "Home";
        ActiveNavigationDestination = "Home";
        NavigationRequested?.Invoke("Home");
    }

    /// <summary>
    /// Navigates to a destination from the floating navigation menu, updates active state, and closes the menu.
    /// </summary>
    public void NavigateToDestination(string? destination)
    {
        var normalized = NormalizeNavigationDestination(destination);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        IsNavigationMenuOpen = false;
        IsSidebarOpen = false;

        var category = string.Equals(normalized, "MLibrary", StringComparison.OrdinalIgnoreCase)
            ? "Settings"
            : normalized;

        ActiveNavigationDestination = normalized;
        ActiveCategory = category;
        foreach (var item in SidebarItems)
        {
            item.IsSelected = string.Equals(item.Title, category, StringComparison.OrdinalIgnoreCase);
        }

        NavigationRequested?.Invoke(normalized);
    }

    /// <summary>
    /// Normalizes a navigation target string to a canonical destination key.
    /// </summary>
    public static string NormalizeNavigationDestination(string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return string.Empty;
        }

        var trimmed = destination.Trim();
        if (string.Equals(trimmed, "Home", StringComparison.OrdinalIgnoreCase))
        {
            return "Home";
        }
        if (string.Equals(trimmed, "Movies", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Library", StringComparison.OrdinalIgnoreCase))
        {
            return "Movies";
        }
        if (string.Equals(trimmed, "TV Shows", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "TVShows", StringComparison.OrdinalIgnoreCase))
        {
            return "TV Shows";
        }
        if (string.Equals(trimmed, "MLibrary", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "MediaLibraries", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Media Libraries", StringComparison.OrdinalIgnoreCase))
        {
            return "MLibrary";
        }
        if (string.Equals(trimmed, "Playlists", StringComparison.OrdinalIgnoreCase))
        {
            return "Playlists";
        }
        if (string.Equals(trimmed, "Online Streaming", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Online", StringComparison.OrdinalIgnoreCase))
        {
            return "Online Streaming";
        }
        if (string.Equals(trimmed, "Settings", StringComparison.OrdinalIgnoreCase))
        {
            return "Settings";
        }

        return trimmed;
    }

    public void OnSelectCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return;

        IsNavigationMenuOpen = false;
        ActiveCategory = category;
        foreach (var item in SidebarItems)
        {
            item.IsSelected = string.Equals(item.Title, category, StringComparison.OrdinalIgnoreCase);
        }

        IsSidebarOpen = false;
        NavigationRequested?.Invoke(category);
    }

    public async Task InitializeAsync()
    {
        CurrentTimeText = DateTime.Now.ToString("h:mm tt");
        await LoadLibraryDataAsync();
    }

    public async Task LoadLibraryDataAsync()
    {
        await _loadLock.WaitAsync();
        try
        {
            await _databaseService.InitializeAsync();

            var movies = await _movieRepository.GetAllAsync();
            var series = await _seriesRepository.GetAllAsync();
            var progressList = await _databaseService.Table<PlaybackProgress>()
                .OrderByDescending(p => p.LastWatchedAt)
                .ToListAsync();

            if (movies.Count > 0 || series.Count > 0)
            {
                await PopulateFromDatabaseAsync(movies, series, progressList);
            }
            else
            {
                SetupEmptyLibraryState();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load library data for HomeViewModel.");
            SetupEmptyLibraryState();
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task PopulateFromDatabaseAsync(
        List<Movie> movies,
        List<Series> series,
        List<PlaybackProgress> progressList)
    {
        // 1. Asynchronous Data Ingestion (pure database queries, off UI thread)
        var allFiles = await _mediaFileRepository.GetAllAsync();
        var filesByMovieId = allFiles
            .Where(f => f.MovieId.HasValue)
            .GroupBy(f => f.MovieId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Hero candidates: all eligible real movies
        var eligibleMovies = movies
            .Where(m => filesByMovieId.ContainsKey(m.Id) && filesByMovieId[m.Id].Any(f => !f.IsMissing))
            .ToList();

        if (eligibleMovies.Count == 0 && movies.Count > 0)
        {
            eligibleMovies = movies.ToList();
        }

        // Maintain stable shuffled sequence across UI navigations/refreshes
        var eligibleIds = eligibleMovies.Select(m => m.Id).ToHashSet();
        if (_heroMovieIdSequence.Count == 0 || !_heroMovieIdSequence.All(id => eligibleIds.Contains(id)) || _heroMovieIdSequence.Count != eligibleMovies.Count)
        {
            var shuffled = new List<Movie>(eligibleMovies);
            var rng = new Random();
            for (int i = shuffled.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }
            _heroMovieIdSequence.Clear();
            _heroMovieIdSequence.AddRange(shuffled.Select(m => m.Id));
        }

        var orderedHeroMovies = _heroMovieIdSequence
            .Select(id => eligibleMovies.FirstOrDefault(m => m.Id == id))
            .Where(m => m != null)
            .Cast<Movie>()
            .ToList();

        if (orderedHeroMovies.Count == 0)
        {
            orderedHeroMovies = eligibleMovies;
        }

        var newHeroItems = new List<HeroBannerItemViewModel>();
        foreach (var m in orderedHeroMovies)
        {
            filesByMovieId.TryGetValue(m.Id, out var mFiles);
            var primaryFile = mFiles?.FirstOrDefault(f => !f.IsMissing) ?? mFiles?.FirstOrDefault();

            string quality = "1080p";
            if (primaryFile != null)
            {
                if (primaryFile.VideoHeight >= 2160) quality = "4K";
                else if (primaryFile.VideoHeight >= 1080) quality = "1080p";
                else if (primaryFile.VideoHeight >= 720) quality = "720p";
            }

            newHeroItems.Add(new HeroBannerItemViewModel
            {
                MovieId = m.Id,
                FilePath = primaryFile?.FilePath,
                Title = m.Title.ToUpperInvariant(),
                Genre = "Feature Film",
                RatingBadge = m.ReleaseYear?.ToString() ?? "HD",
                QualityBadge = quality,
                Description = string.IsNullOrWhiteSpace(m.Edition)
                    ? "Available in your local library."
                    : $"{m.Edition} • Local Media",
                BackdropPath = m.BackdropPath ?? m.PosterPath,
                ActionButtonText = "Play Movie"
            });
        }

        // Check persistent library exclusions
        HashSet<string> excludedPaths = new(StringComparer.OrdinalIgnoreCase);
        if (_exclusionRepository != null)
        {
            try
            {
                var exclusions = await _exclusionRepository.GetAllAsync();
                foreach (var ex in exclusions)
                {
                    excludedPaths.Add(ex.Path);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load library exclusions for Home recently added.");
            }
        }

        var seriesById = series.ToDictionary(s => s.Id);
        var episodeCache = new Dictionary<int, Episode>();
        var seasonCache = new Dictionary<int, Season>();

        // 2. Recently Added Row (All eligible discovered video files, newest first)
        MediaRowViewModel? recentlyAddedRow = null;
        var activeFiles = allFiles
            .Where(f => !f.IsMissing && !excludedPaths.Contains(f.FilePath))
            .OrderByDescending(f => f.LastScannedAt)
            .ThenByDescending(f => f.Id)
            .ToList();

        if (activeFiles.Count > 0)
        {
            recentlyAddedRow = new MediaRowViewModel { Title = "Recently Added" };
            foreach (var file in activeFiles)
            {
                if (file.MovieId.HasValue)
                {
                    var m = movies.FirstOrDefault(x => x.Id == file.MovieId.Value);
                    if (m == null) continue;

                    string subtitle = string.IsNullOrWhiteSpace(m.Edition)
                        ? (m.ReleaseYear?.ToString() ?? "Movie")
                        : $"{m.Edition} • {m.ReleaseYear?.ToString() ?? "Movie"}";

                    var card = new MediaCardViewModel
                    {
                        Id = m.Id,
                        MovieId = m.Id,
                        MediaFileId = file.Id,
                        FilePath = file.FilePath,
                        FileSizeBytes = file.SizeBytes,
                        FileModifiedUtc = file.FileModifiedAt,
                        Title = m.Title,
                        Subtitle = subtitle,
                        PosterPath = m.PosterPath,
                        BackdropPath = m.BackdropPath,
                        QualityTag = (file.VideoHeight >= 2160) ? "4K" : "1080p",
                        IsMovie = true,
                        IsSample = false,
                        SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{m.Id}")),
                        DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{m.Id}")),
                        PlayCommand = new RelayCommand(() => RaisePlaybackRequested(file.FilePath, m.Id, null))
                    };
                    recentlyAddedRow.Items.Add(card);
                }
                else if (file.EpisodeId.HasValue)
                {
                    if (!episodeCache.TryGetValue(file.EpisodeId.Value, out var ep))
                    {
                        ep = await _episodeRepository.GetByIdAsync(file.EpisodeId.Value);
                        if (ep != null) episodeCache[file.EpisodeId.Value] = ep;
                    }
                    if (ep == null) continue;

                    seriesById.TryGetValue(ep.SeriesId, out var s);
                    if (s == null)
                    {
                        s = await _seriesRepository.GetByIdAsync(ep.SeriesId);
                        if (s != null) seriesById[s.Id] = s;
                    }

                    if (!seasonCache.TryGetValue(ep.SeasonId, out var season))
                    {
                        season = await _seasonRepository.GetByIdAsync(ep.SeasonId);
                        if (season != null) seasonCache[ep.SeasonId] = season;
                    }

                    var sNum = season?.SeasonNumber ?? 1;
                    var epTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.EpisodeNumber}" : ep.Title;
                    var showTitle = s?.Title ?? "TV Show";

                    var card = new MediaCardViewModel
                    {
                        Id = ep.Id,
                        EpisodeId = ep.Id,
                        MediaFileId = file.Id,
                        FilePath = file.FilePath,
                        FileSizeBytes = file.SizeBytes,
                        FileModifiedUtc = file.FileModifiedAt,
                        Title = showTitle,
                        Subtitle = $"S{sNum}E{ep.EpisodeNumber} • {epTitle}",
                        PosterPath = ep.ThumbnailPath ?? s?.PosterPath,
                        BackdropPath = s?.BackdropPath ?? ep.ThumbnailPath,
                        QualityTag = (file.VideoHeight >= 2160) ? "4K" : "1080p",
                        IsEpisode = true,
                        IsSample = false,
                        SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{s?.Id}")),
                        DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{s?.Id}")),
                        PlayCommand = new RelayCommand(() => RaisePlaybackRequested(file.FilePath, null, ep.Id))
                    };
                    recentlyAddedRow.Items.Add(card);
                }
                else
                {
                    var card = new MediaCardViewModel
                    {
                        Id = file.Id,
                        MediaFileId = file.Id,
                        FilePath = file.FilePath,
                        FileSizeBytes = file.SizeBytes,
                        FileModifiedUtc = file.FileModifiedAt,
                        Title = Path.GetFileNameWithoutExtension(file.FileName),
                        Subtitle = "Video File",
                        QualityTag = (file.VideoHeight >= 2160) ? "4K" : "1080p",
                        IsMovie = false,
                        IsEpisode = false,
                        IsSample = false,
                        SelectCommand = new RelayCommand(() => RaisePlaybackRequested(file.FilePath, null, null)),
                        DetailsCommand = new RelayCommand(() => RaisePlaybackRequested(file.FilePath, null, null)),
                        PlayCommand = new RelayCommand(() => RaisePlaybackRequested(file.FilePath, null, null))
                    };
                    recentlyAddedRow.Items.Add(card);
                }
            }
        }

        // 3. Continue Watching Row (genuine extracted frame artwork & progress)
        MediaRowViewModel? continueRow = null;
        if (progressList.Count > 0)
        {
            continueRow = new MediaRowViewModel { Title = "Continue Watching" };
            foreach (var prog in progressList.Take(10))
            {
                if (prog.MovieId.HasValue)
                {
                    var m = movies.FirstOrDefault(x => x.Id == prog.MovieId.Value);
                    if (m == null) continue;

                    filesByMovieId.TryGetValue(m.Id, out var mFiles);
                    if (mFiles != null && mFiles.Count > 0 && mFiles.All(f => f.IsMissing))
                    {
                        continue;
                    }

                    var primaryFile = mFiles?.FirstOrDefault(f => f.Id == prog.MediaFileId && !f.IsMissing) ??
                                      mFiles?.FirstOrDefault(f => !f.IsMissing) ??
                                      mFiles?.FirstOrDefault();

                    if (primaryFile == null) continue;

                    long posSec = (long)TimeSpan.FromTicks(prog.PositionTicks).TotalSeconds;

                    // Check for cached position thumbnail
                    string? cachedThumb = null;
                    if (_artworkStorageService != null)
                    {
                        var fileHash = _artworkStorageService.ComputeMediaHash(
                            primaryFile.FilePath,
                            primaryFile.SizeBytes,
                            primaryFile.FileModifiedAt);

                        if (_artworkStorageService.HasValidPositionThumbnail(fileHash, posSec, out var validPath))
                        {
                            cachedThumb = validPath;
                        }
                    }

                    var card = new MediaCardViewModel
                    {
                        Id = m.Id,
                        MovieId = m.Id,
                        MediaFileId = prog.MediaFileId,
                        FilePath = primaryFile.FilePath,
                        FileSizeBytes = primaryFile.SizeBytes,
                        FileModifiedUtc = primaryFile.FileModifiedAt,
                        PositionTicks = prog.PositionTicks,
                        DurationTicks = prog.DurationTicks,
                        Title = m.Title,
                        Subtitle = $"Continue • {Math.Round(prog.PositionPercentage * 100)}%",
                        ProgressPercentage = prog.PositionPercentage,
                        PositionThumbnailPath = cachedThumb,
                        BackdropPath = m.BackdropPath,
                        PosterPath = m.PosterPath,
                        QualityTag = (primaryFile.VideoHeight >= 2160) ? "4K" : "1080p",
                        IsMovie = true,
                        IsSample = false,
                        SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{m.Id}")),
                        DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{m.Id}")),
                        PlayCommand = new RelayCommand(() => RaisePlaybackRequested(primaryFile.FilePath, m.Id, null))
                    };

                    // Asynchronously extract and cache position thumbnail if not yet cached
                    if (cachedThumb == null && _hoverPreviewService != null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var extracted = await _hoverPreviewService.GetOrExtractPositionThumbnailAsync(
                                    primaryFile.FilePath,
                                    primaryFile.SizeBytes,
                                    primaryFile.FileModifiedAt,
                                    posSec);

                                if (!string.IsNullOrEmpty(extracted))
                                {
                                    RunOnUi(() => card.PositionThumbnailPath = extracted);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Background position thumbnail extraction skipped for {Path}", primaryFile.FilePath);
                            }
                        });
                    }

                    continueRow.Items.Add(card);
                }
                else if (prog.EpisodeId.HasValue)
                {
                    if (!episodeCache.TryGetValue(prog.EpisodeId.Value, out var ep))
                    {
                        ep = await _episodeRepository.GetByIdAsync(prog.EpisodeId.Value);
                        if (ep != null) episodeCache[prog.EpisodeId.Value] = ep;
                    }
                    if (ep == null) continue;

                    seriesById.TryGetValue(ep.SeriesId, out var s);
                    if (s == null)
                    {
                        s = await _seriesRepository.GetByIdAsync(ep.SeriesId);
                        if (s != null) seriesById[s.Id] = s;
                    }

                    if (!seasonCache.TryGetValue(ep.SeasonId, out var season))
                    {
                        season = await _seasonRepository.GetByIdAsync(ep.SeasonId);
                        if (season != null) seasonCache[ep.SeasonId] = season;
                    }

                    var epFiles = allFiles.Where(f => f.EpisodeId == ep.Id).ToList();
                    if (epFiles.Count > 0 && epFiles.All(f => f.IsMissing))
                    {
                        continue;
                    }

                    var primaryFile = epFiles.FirstOrDefault(f => f.Id == prog.MediaFileId && !f.IsMissing) ??
                                      epFiles.FirstOrDefault(f => !f.IsMissing) ??
                                      epFiles.FirstOrDefault();

                    if (primaryFile == null) continue;

                    long posSec = (long)TimeSpan.FromTicks(prog.PositionTicks).TotalSeconds;

                    string? cachedThumb = null;
                    if (_artworkStorageService != null)
                    {
                        var fileHash = _artworkStorageService.ComputeMediaHash(
                            primaryFile.FilePath,
                            primaryFile.SizeBytes,
                            primaryFile.FileModifiedAt);

                        if (_artworkStorageService.HasValidPositionThumbnail(fileHash, posSec, out var validPath))
                        {
                            cachedThumb = validPath;
                        }
                    }

                    var sNum = season?.SeasonNumber ?? 1;
                    var epTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.EpisodeNumber}" : ep.Title;
                    var showTitle = s?.Title ?? "TV Show";

                    var card = new MediaCardViewModel
                    {
                        Id = ep.Id,
                        EpisodeId = ep.Id,
                        MediaFileId = prog.MediaFileId,
                        FilePath = primaryFile.FilePath,
                        FileSizeBytes = primaryFile.SizeBytes,
                        FileModifiedUtc = primaryFile.FileModifiedAt,
                        PositionTicks = prog.PositionTicks,
                        DurationTicks = prog.DurationTicks,
                        Title = showTitle,
                        Subtitle = $"S{sNum}E{ep.EpisodeNumber} • {epTitle} ({Math.Round(prog.PositionPercentage * 100)}%)",
                        ProgressPercentage = prog.PositionPercentage,
                        PositionThumbnailPath = cachedThumb,
                        BackdropPath = s?.BackdropPath ?? ep.ThumbnailPath,
                        PosterPath = ep.ThumbnailPath ?? s?.PosterPath,
                        QualityTag = (primaryFile.VideoHeight >= 2160) ? "4K" : "1080p",
                        IsEpisode = true,
                        IsSample = false,
                        SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{s?.Id}")),
                        DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{s?.Id}")),
                        PlayCommand = new RelayCommand(() => RaisePlaybackRequested(primaryFile.FilePath, null, ep.Id))
                    };

                    if (cachedThumb == null && _hoverPreviewService != null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var extracted = await _hoverPreviewService.GetOrExtractPositionThumbnailAsync(
                                    primaryFile.FilePath,
                                    primaryFile.SizeBytes,
                                    primaryFile.FileModifiedAt,
                                    posSec);

                                if (!string.IsNullOrEmpty(extracted))
                                {
                                    RunOnUi(() => card.PositionThumbnailPath = extracted);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Background position thumbnail extraction skipped for {Path}", primaryFile.FilePath);
                            }
                        });
                    }

                    continueRow.Items.Add(card);
                }
            }
        }

        // 4. Movies Row
        MediaRowViewModel? moviesRow = null;
        if (movies.Count > 0)
        {
            moviesRow = new MediaRowViewModel { Title = "Movies" };
            foreach (var movie in movies)
            {
                filesByMovieId.TryGetValue(movie.Id, out var mFiles);
                if (mFiles != null && mFiles.Count > 0 && mFiles.All(f => f.IsMissing))
                {
                    continue;
                }

                var primaryFile = mFiles?.FirstOrDefault(f => !f.IsMissing) ?? mFiles?.FirstOrDefault();
                if (mFiles != null && mFiles.Count > 0 && primaryFile == null) continue;

                var card = new MediaCardViewModel
                {
                    Id = movie.Id,
                    MovieId = movie.Id,
                    MediaFileId = primaryFile?.Id,
                    FilePath = primaryFile?.FilePath,
                    FileSizeBytes = primaryFile?.SizeBytes ?? 0,
                    FileModifiedUtc = primaryFile?.FileModifiedAt,
                    Title = movie.Title,
                    Subtitle = movie.ReleaseYear?.ToString() ?? "Movie",
                    PosterPath = movie.PosterPath,
                    BackdropPath = movie.BackdropPath,
                    QualityTag = primaryFile != null && primaryFile.VideoHeight >= 2160 ? "4K" : "1080p",
                    IsMovie = true,
                    IsSample = false,
                    SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{movie.Id}")),
                    DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"MovieDetails:{movie.Id}")),
                    PlayCommand = primaryFile != null
                        ? new RelayCommand(() => RaisePlaybackRequested(primaryFile.FilePath, movie.Id, null))
                        : null
                };

                moviesRow.Items.Add(card);
            }
        }

        // 5. TV Series Row
        MediaRowViewModel? tvRow = null;
        if (series.Count > 0)
        {
            tvRow = new MediaRowViewModel { Title = "TV Shows" };
            foreach (var show in series)
            {
                var episodes = await _episodeRepository.GetBySeriesIdAsync(show.Id);
                var epIds = episodes.Select(e => e.Id).ToHashSet();
                var showFiles = allFiles.Where(f => f.EpisodeId.HasValue && epIds.Contains(f.EpisodeId.Value)).ToList();
                if (showFiles.Count == 0 || showFiles.All(f => f.IsMissing))
                {
                    continue;
                }

                var card = new MediaCardViewModel
                {
                    Id = show.Id,
                    Title = show.Title,
                    Subtitle = show.StartYear.HasValue ? $"{show.StartYear.Value} • TV Series" : "TV Series",
                    PosterPath = show.PosterPath,
                    BackdropPath = show.BackdropPath,
                    IsEpisode = true,
                    IsSample = false,
                    SelectCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{show.Id}")),
                    DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke($"SeriesDetails:{show.Id}"))
                };

                tvRow.Items.Add(card);
            }
        }

        // 6. UI Synchronization & Atomicity: apply all collections and properties on the UI thread
        await RunOnUiAsync(() =>
        {
            _heroRotationTimer.Stop();
            Rows.Clear();
            _heroItems.Clear();

            if (newHeroItems.Count > 0)
            {
                _heroItems.AddRange(newHeroItems);
                _currentHeroIndex = 0;
                ApplyHeroItem(_heroItems[0], 0);

                Hero.SetupDots(_heroItems.Count, index => SwitchToHeroIndex(index));

                Hero.PlayCommand = new RelayCommand(() =>
                {
                    if (!string.IsNullOrEmpty(Hero.TargetFilePath))
                    {
                        RaisePlaybackRequested(Hero.TargetFilePath, Hero.TargetMovieId);
                    }
                    else if (Hero.TargetMovieId > 0)
                    {
                        NavigationRequested?.Invoke($"MovieDetails:{Hero.TargetMovieId}");
                    }
                });

                Hero.DetailsCommand = new RelayCommand(() =>
                {
                    if (Hero.TargetMovieId > 0)
                    {
                        NavigationRequested?.Invoke($"MovieDetails:{Hero.TargetMovieId}");
                    }
                });

                Hero.PauseCommand = new RelayCommand(PauseHeroRotation);
                Hero.ResumeCommand = new RelayCommand(ResumeHeroRotation);
                Hero.NextCommand = new RelayCommand(NextHeroItem);
                Hero.PreviousCommand = new RelayCommand(PreviousHeroItem);

                if (_heroItems.Count > 1 && !_isRotationPaused)
                {
                    _heroRotationTimer.Start();
                }
            }
            else
            {
                Hero = new HeroBannerViewModel
                {
                    Title = "RIVER",
                    Genre = "Local Media Library",
                    RatingBadge = "Library",
                    QualityBadge = "Ready",
                    Description = "Browse your television series and local video collection below.",
                    ActionButtonText = "Browse Series",
                    ActionCommand = new RelayCommand(() => NavigationRequested?.Invoke("TV Shows")),
                    PlayCommand = new RelayCommand(() => NavigationRequested?.Invoke("TV Shows")),
                    DetailsCommand = new RelayCommand(() => NavigationRequested?.Invoke("TV Shows")),
                    IsSample = false
                };
            }

            if (recentlyAddedRow != null && recentlyAddedRow.Items.Count > 0)
            {
                Rows.Add(recentlyAddedRow);
            }

            if (continueRow != null && continueRow.Items.Count > 0)
            {
                Rows.Add(continueRow);
            }

            if (moviesRow != null && moviesRow.Items.Count > 0)
            {
                Rows.Add(moviesRow);
            }

            if (tvRow != null && tvRow.Items.Count > 0)
            {
                Rows.Add(tvRow);
            }

            HasActualLibraryData = true;
            IsLibraryEmpty = false;
        });
    }

    private void ApplyHeroItem(HeroBannerItemViewModel item, int index)
    {
        Hero.Title = item.Title;
        Hero.Genre = item.Genre;
        Hero.RatingBadge = item.RatingBadge;
        Hero.QualityBadge = item.QualityBadge;
        Hero.Description = item.Description;
        Hero.BackdropPath = item.BackdropPath;
        Hero.TargetMovieId = item.MovieId;
        Hero.TargetFilePath = item.FilePath;
        Hero.ActionButtonText = item.ActionButtonText;
        Hero.ActiveIndex = index;
        HeroDotIndex = index;
    }

    public void SwitchToHeroIndex(int index)
    {
        if (_heroItems.Count == 0) return;

        _currentHeroIndex = Math.Clamp(index, 0, _heroItems.Count - 1);
        ApplyHeroItem(_heroItems[_currentHeroIndex], _currentHeroIndex);
    }

    public void NextHeroItem()
    {
        if (_heroItems.Count <= 1) return;

        var nextIndex = (_currentHeroIndex + 1) % _heroItems.Count;
        SwitchToHeroIndex(nextIndex);
    }

    public void PreviousHeroItem()
    {
        if (_heroItems.Count <= 1) return;

        var prevIndex = (_currentHeroIndex - 1 + _heroItems.Count) % _heroItems.Count;
        SwitchToHeroIndex(prevIndex);
    }

    public void PauseHeroRotation()
    {
        _isRotationPaused = true;
        _heroRotationTimer.Stop();
    }

    public void ResumeHeroRotation()
    {
        _isRotationPaused = false;
        if (_heroItems.Count > 1)
        {
            _heroRotationTimer.Stop();
            _heroRotationTimer.Start();
        }
    }

    private void OnHeroRotationTimerElapsed(object? sender, ElapsedEventArgs e)
    {
        if (_isRotationPaused || _heroItems.Count <= 1) return;

        void Advance()
        {
            if (_isRotationPaused || _heroItems.Count <= 1) return;
            NextHeroItem();
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Advance);
        }
        else
        {
            Advance();
        }
    }

    public void SetupEmptyLibraryState()
    {
        RunOnUi(() =>
        {
            _heroRotationTimer.Stop();
            Rows.Clear();
            _heroItems.Clear();

            Hero = new HeroBannerViewModel
            {
                Title = "RIVER",
                Genre = "Local Media Library",
                RatingBadge = "Offline",
                QualityBadge = "Ready",
                Description = "Connect your storage drives and add an MLibrary folder in Settings to start cataloging and enjoying your local media collection.",
                ActionButtonText = "Manage Libraries",
                ActionCommand = ManageLibrariesCommand,
                PlayCommand = ManageLibrariesCommand,
                DetailsCommand = ManageLibrariesCommand,
                IsSample = false
            };

            HasActualLibraryData = false;
            IsLibraryEmpty = true;
        });
    }

    private async Task RefreshLibraryAsync()
    {
        try
        {
            await _importService.ImportAsync();
            await LoadLibraryDataAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh library.");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _heroRotationTimer.Stop();
        _heroRotationTimer.Dispose();
        _loadLock.Dispose();

        if (_artworkPipelineService != null)
        {
            _artworkPipelineService.ArtworkUpdated -= OnArtworkUpdated;
        }
    }
}
