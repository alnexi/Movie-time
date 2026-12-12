using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.ViewModels;
using MovieTime.Core.Artwork;
using MovieTime.Core.Database;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Library;
using MovieTime.Core.Parsing;
using MovieTime.Core.Scanning;
using MovieTime.Core.Services;
using Xunit;

namespace MovieTime.Tests;

public sealed class HomeNavigationMenuTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly SeriesRepository _seriesRepository;
    private readonly SeasonRepository _seasonRepository;
    private readonly EpisodeRepository _episodeRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly ScanRootService _scanRootService;
    private readonly LibraryImportService _importService;
    private readonly ArtworkStorageService _artworkStorageService;
    private readonly MLibraryManagerService _libraryManagerService;

    public HomeNavigationMenuTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "HomeNavMenuTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test_home_nav_menu.db");

        var storagePathService = new StoragePathService(_tempDir);
        _artworkStorageService = new ArtworkStorageService(storagePathService, NullLogger<ArtworkStorageService>.Instance);
        _databaseService = new DatabaseService(storagePathService, NullLogger<DatabaseService>.Instance, dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _movieRepository = new MovieRepository(_databaseService);
        _seriesRepository = new SeriesRepository(_databaseService);
        _seasonRepository = new SeasonRepository(_databaseService);
        _episodeRepository = new EpisodeRepository(_databaseService);
        _mediaFileRepository = new MediaFileRepository(_databaseService);
        var scanRootRepo = new ScanRootRepository(_databaseService);
        _scanRootService = new ScanRootService(scanRootRepo, NullLogger<ScanRootService>.Instance);

        var scanner = new MediaScannerService(NullLogger<MediaScannerService>.Instance);
        var parser = new FilenameParserEngine(NullLogger<FilenameParserEngine>.Instance);
        _importService = new LibraryImportService(
            _scanRootService,
            scanner,
            parser,
            _databaseService,
            _movieRepository,
            _seriesRepository,
            _seasonRepository,
            _episodeRepository,
            _mediaFileRepository,
            NullLogger<LibraryImportService>.Instance);

        _libraryManagerService = new MLibraryManagerService(
            _scanRootService,
            _importService,
            NullLogger<MLibraryManagerService>.Instance);
    }

    public void Dispose()
    {
        _databaseService.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // Ignore cleanup issues on temp test directory
        }
    }

    private HomeViewModel CreateHomeViewModel()
    {
        return new HomeViewModel(
            _databaseService,
            _movieRepository,
            _seriesRepository,
            _seasonRepository,
            _episodeRepository,
            _mediaFileRepository,
            _scanRootService,
            _importService,
            null,
            null,
            _artworkStorageService,
            null,
            NullLogger<HomeViewModel>.Instance);
    }

    [Fact]
    public void NavigationMenu_InitialState_IsClosedWithHomeActive()
    {
        using var vm = CreateHomeViewModel();

        Assert.False(vm.IsNavigationMenuOpen);
        Assert.Equal("Home", vm.ActiveNavigationDestination);
    }

    [Fact]
    public void ToggleAndOpenCloseCommands_HandleRapidRepeatedTransitionsCleanly()
    {
        using var vm = CreateHomeViewModel();

        for (int i = 0; i < 6; i++)
        {
            vm.ToggleNavigationMenuCommand.Execute(null);
            Assert.True(vm.IsNavigationMenuOpen);
            vm.ToggleNavigationMenuCommand.Execute(null);
            Assert.False(vm.IsNavigationMenuOpen);
        }

        vm.OpenNavigationMenuCommand.Execute(null);
        vm.OpenNavigationMenuCommand.Execute(null);
        Assert.True(vm.IsNavigationMenuOpen);

        vm.CloseNavigationMenuCommand.Execute(null);
        vm.CloseNavigationMenuCommand.Execute(null);
        Assert.False(vm.IsNavigationMenuOpen);
    }

    [Theory]
    [InlineData("Home", "Home", "Home")]
    [InlineData("Movies", "Movies", "Movies")]
    [InlineData("TV Shows", "TV Shows", "TV Shows")]
    [InlineData("MLibrary", "MLibrary", "Settings")]
    [InlineData("Online Streaming", "Online Streaming", "Online Streaming")]
    [InlineData("Playlists", "Playlists", "Playlists")]
    [InlineData("Settings", "Settings", "Settings")]
    public void NavigateMenuDestinationCommand_EmitsExpectedTargetAndClosesMenu(
        string destinationInput,
        string expectedTarget,
        string expectedCategory)
    {
        using var vm = CreateHomeViewModel();
        vm.OpenNavigationMenuCommand.Execute(null);
        vm.IsSidebarOpen = true;

        var requestedTargets = new List<string>();
        vm.NavigationRequested += target => requestedTargets.Add(target);

        vm.NavigateMenuDestinationCommand.Execute(destinationInput);

        Assert.False(vm.IsNavigationMenuOpen);
        Assert.False(vm.IsSidebarOpen);
        Assert.Equal(expectedTarget, vm.ActiveNavigationDestination);
        Assert.Equal(expectedCategory, vm.ActiveCategory);
        Assert.Single(requestedTargets);
        Assert.Equal(expectedTarget, requestedTargets[0]);
    }

    [Theory]
    [InlineData("Library", "Movies")]
    [InlineData("tvshows", "TV Shows")]
    [InlineData("MediaLibraries", "MLibrary")]
    [InlineData("Media Libraries", "MLibrary")]
    [InlineData("Online", "Online Streaming")]
    [InlineData("  playlists ", "Playlists")]
    public void NormalizeNavigationDestination_MapsExpectedAliases(string rawInput, string expectedCanonical)
    {
        Assert.Equal(expectedCanonical, HomeViewModel.NormalizeNavigationDestination(rawInput));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NavigateMenuDestinationCommand_IgnoresEmptyInputWithoutClosingOrNavigating(string? emptyInput)
    {
        using var vm = CreateHomeViewModel();
        vm.OpenNavigationMenuCommand.Execute(null);
        string? navigated = null;
        vm.NavigationRequested += target => navigated = target;

        vm.NavigateMenuDestinationCommand.Execute(emptyInput);

        Assert.True(vm.IsNavigationMenuOpen);
        Assert.Null(navigated);
    }

    [Fact]
    public void NavigateHomeCommand_BackChevronPreservesHomeNavigationAndClosesOpenMenu()
    {
        using var vm = CreateHomeViewModel();
        vm.NavigateMenuDestinationCommand.Execute("Movies");
        vm.OpenNavigationMenuCommand.Execute(null);
        string? navigated = null;
        vm.NavigationRequested += target => navigated = target;

        vm.NavigateHomeCommand.Execute(null);

        Assert.False(vm.IsNavigationMenuOpen);
        Assert.False(vm.IsSidebarOpen);
        Assert.Equal("Home", vm.ActiveNavigationDestination);
        Assert.Equal("Home", vm.ActiveCategory);
        Assert.Equal("Home", navigated);
    }

    [Fact]
    public void SettingsViewModel_MediaLibraryTabIndexZeroRestoresFromOtherTabs()
    {
        using var settingsVm = new SettingsViewModel(_libraryManagerService, NullLogger<SettingsViewModel>.Instance);

        settingsVm.SelectedTabIndex = 2;
        Assert.True(settingsVm.IsUpdatesTabSelected);

        settingsVm.SelectedTabIndex = 0;
        Assert.Equal(0, settingsVm.SelectedTabIndex);
        Assert.True(settingsVm.IsGeneralTabSelected);
        Assert.False(settingsVm.IsThemeTabSelected);
        Assert.False(settingsVm.IsUpdatesTabSelected);
    }
}
