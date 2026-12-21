using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.ViewModels;
using MovieTime.Core.Database;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Library;
using MovieTime.Core.Library.Models;
using MovieTime.Core.Playback;
using MovieTime.Core.Services;
using MovieTime.Core.Theme;
using Xunit;

namespace MovieTime.Tests;

public sealed class PlayerHudStyleTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly StoragePathService _storagePathService;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly PlaybackProgressRepository _progressRepository;

    public PlayerHudStyleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "HudStyleTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_hud_style.db");
        _storagePathService = new StoragePathService(_tempDir);

        _databaseService = new DatabaseService(_storagePathService, NullLogger<DatabaseService>.Instance, _dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _movieRepository = new MovieRepository(_databaseService);
        _mediaFileRepository = new MediaFileRepository(_databaseService);
        _progressRepository = new PlaybackProgressRepository(_databaseService);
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
            // Best-effort cleanup for temp test folder
        }
    }

    private PlayerViewModel CreatePlayerViewModel(
        IVlcPlayerService playerService,
        IThemeSettingsService? themeSettingsService = null,
        IHudInactivityTimer? hudTimer = null,
        QueuedTestDispatcherService? dispatcher = null,
        bool canOverrideHudAppearance = false)
    {
        return new PlayerViewModel(
            playerService,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance,
            dispatcher: dispatcher,
            hudInactivityTimer: hudTimer,
            themeSettingsService: themeSettingsService,
            canOverrideHudAppearance: canOverrideHudAppearance);
    }

    private SettingsViewModel CreateSettingsViewModel(
        IThemeSettingsService themeSettingsService,
        QueuedTestDispatcherService? dispatcher = null)
    {
        var themeManager = new ThemeManagerService(
            themeSettingsService,
            paletteApplier: null,
            logger: NullLogger<ThemeManagerService>.Instance);

        return new SettingsViewModel(
            new StubHudLibraryManagerService(),
            themeManager: themeManager,
            autoSyncService: null,
            updateService: null,
            updateLifecycle: null,
            dispatcher: dispatcher,
            logger: NullLogger<SettingsViewModel>.Instance,
            themeSettingsService: themeSettingsService);
    }

    private string CreateDummyVideoFile(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, "dummy-video");
        return path;
    }

    private string SettingsFile => Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");

    [Fact]
    public async Task DefaultHudStyle_IsMinimalForNewUsers()
    {
        // A brand-new settings object, and a new installation with no file, both default to Minimal.
        Assert.Equal(PlayerHudStyle.Minimal, new ThemeSettings().PlayerHudStyle);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);

        using var settingsVm = CreateSettingsViewModel(service);
        Assert.Equal(PlayerHudStyle.Minimal, settingsVm.PlayerHudStyle);
        Assert.True(settingsVm.IsMinimalHudStyleSelected);
        Assert.False(settingsVm.IsClassicHudStyleSelected);
        Assert.Equal("Minimal", settingsVm.ActiveHudStyleDisplayName);

        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, service);
        Assert.Equal(PlayerHudStyle.Minimal, playerVm.HudStyle);
        Assert.True(playerVm.IsMinimalHudStyle);
        Assert.False(playerVm.IsClassicHudStyle);

        // HUD style reuses the existing theme settings file rather than adding another one.
        var configFiles = Directory.GetFiles(_storagePathService.ConfigDirectory, "*.json");
        Assert.Single(configFiles);
        Assert.Equal("theme_settings.json", Path.GetFileName(configFiles[0]));
    }

    [Fact]
    public async Task HudStyle_PersistsClassicAndMinimalAcrossRestarts()
    {
        var firstService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await firstService.LoadSettingsAsync();

        using (var settingsVm = CreateSettingsViewModel(firstService))
        {
            await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Minimal);
            Assert.Equal(PlayerHudStyle.Minimal, settingsVm.PlayerHudStyle);
            Assert.True(settingsVm.IsMinimalHudStyleSelected);
            Assert.False(settingsVm.IsClassicHudStyleSelected);
            Assert.Equal("Minimal", settingsVm.ActiveHudStyleDisplayName);

            // WinUI unchecks the previously selected radio; that must not change the selection.
            settingsVm.IsMinimalHudStyleSelected = false;
            Assert.Equal(PlayerHudStyle.Minimal, settingsVm.PlayerHudStyle);
        }

        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await restartedService.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Minimal, restored.PlayerHudStyle);

        using var restoredVm = CreateSettingsViewModel(restartedService);
        Assert.Equal(PlayerHudStyle.Minimal, restoredVm.PlayerHudStyle);
        Assert.True(restoredVm.IsMinimalHudStyleSelected);

        await restoredVm.SetPlayerHudStyleAsync(PlayerHudStyle.Classic);

        var thirdService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restoredAgain = await thirdService.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Classic, restoredAgain.PlayerHudStyle);
    }

    [Fact]
    public async Task LegacySettingsFileWithoutHudStyle_LoadsAsMinimalWithoutLosingValues()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            "{\"ThemeValue\":0.35,\"ReducedMotion\":true,\"AmbientAnimationEnabled\":false,\"PlayerHudAppearance\":\"Transparent\"}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);
        Assert.Equal(PlayerHudAppearance.Transparent, loaded.PlayerHudAppearance);
        Assert.Equal(0.35, loaded.ThemeValue, precision: 2);
        Assert.True(loaded.ReducedMotion);
        Assert.False(loaded.AmbientAnimationEnabled);
        Assert.Equal(75, loaded.PlayerHudSizePercent);
    }

    [Fact]
    public async Task SavedClassicHudStyle_IsPreservedAcrossUpgrade()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            "{\"PlayerHudStyle\":\"Classic\",\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudSizePercent\":90}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(PlayerHudStyle.Classic, loaded.PlayerHudStyle);
        // Appearance and size are not touched by the style default.
        Assert.Equal(PlayerHudAppearance.Transparent, loaded.PlayerHudAppearance);
        Assert.Equal(90, loaded.PlayerHudSizePercent);
    }

    [Fact]
    public async Task SavedMinimalHudStyle_IsPreservedAcrossUpgrade()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            "{\"PlayerHudStyle\":\"Minimal\"}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);
    }

    [Fact]
    public async Task SelectingClassicInSettings_SurvivesRestart()
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Minimal, service.CurrentSettings.PlayerHudStyle);

        using (var settingsVm = CreateSettingsViewModel(service))
        {
            await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Classic);
        }

        var restarted = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var reloaded = await restarted.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Classic, reloaded.PlayerHudStyle);
    }

    [Theory]
    [InlineData("{\"PlayerHudAppearance\":\"Transparent\"}")]
    [InlineData("{\"PlayerHudStyle\":\"UnknownStyle\",\"PlayerHudAppearance\":\"Transparent\"}")]
    [InlineData("{\"PlayerHudStyle\":999,\"PlayerHudAppearance\":\"Transparent\"}")]
    [InlineData("{\"PlayerHudStyle\":null,\"PlayerHudAppearance\":\"Transparent\"}")]
    [InlineData("{\"PlayerHudStyle\":{},\"PlayerHudAppearance\":\"Transparent\"}")]
    [InlineData("{\"PlayerHudStyle\":[],\"PlayerHudAppearance\":\"Transparent\"}")]
    public async Task InvalidOrMissingHudStyle_FallsBackToMinimalWithoutLosingAppearance(string jsonPayload)
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(SettingsFile, jsonPayload);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);
        Assert.Equal(PlayerHudAppearance.Transparent, loaded.PlayerHudAppearance);
    }

    [Fact]
    public async Task CorruptedJsonAndInvalidStyleCast_FallBackSafelyToMinimal()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(SettingsFile, "{ not valid json !!");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);

        await service.UpdatePlayerHudStyleAsync((PlayerHudStyle)42);
        Assert.Equal(PlayerHudStyle.Minimal, service.CurrentSettings.PlayerHudStyle);
    }

    [Theory]
    [InlineData(PlayerHudStyle.Classic, PlayerHudAppearance.Tinted)]
    [InlineData(PlayerHudStyle.Classic, PlayerHudAppearance.Transparent)]
    [InlineData(PlayerHudStyle.Classic, PlayerHudAppearance.Blur)]
    [InlineData(PlayerHudStyle.Minimal, PlayerHudAppearance.Tinted)]
    [InlineData(PlayerHudStyle.Minimal, PlayerHudAppearance.Transparent)]
    [InlineData(PlayerHudStyle.Minimal, PlayerHudAppearance.Blur)]
    public async Task HudStyleAndHudAppearance_AreIndependentInAllSixCombinations(
        PlayerHudStyle style,
        PlayerHudAppearance appearance)
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.LoadSettingsAsync();

        using var settingsVm = CreateSettingsViewModel(service);
        await settingsVm.SetPlayerHudStyleAsync(style);
        await settingsVm.SetPlayerHudAppearanceAsync(appearance);

        Assert.Equal(style, settingsVm.PlayerHudStyle);
        Assert.Equal(appearance, settingsVm.PlayerHudAppearance);
        Assert.Equal(style == PlayerHudStyle.Minimal, settingsVm.IsMinimalHudStyleSelected);
        Assert.Equal(appearance == PlayerHudAppearance.Transparent, settingsVm.IsGlassHudSelected);
        Assert.Equal(appearance == PlayerHudAppearance.Blur, settingsVm.IsBlurHudSelected);

        // Both selections survive a restart independently.
        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await restartedService.LoadSettingsAsync();
        Assert.Equal(style, restored.PlayerHudStyle);
        Assert.Equal(appearance, restored.PlayerHudAppearance);

        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, restartedService);
        await playerVm.InitializeAsync(CreateDummyVideoFile($"combo_{style}_{appearance}.mkv"));

        Assert.Equal(style, playerVm.HudStyle);
        Assert.Equal(appearance, playerVm.HudAppearance);
        Assert.Equal(style == PlayerHudStyle.Minimal, playerVm.IsMinimalHudStyle);
        Assert.Equal(appearance == PlayerHudAppearance.Transparent, playerVm.IsGlassHud);
        Assert.Equal(appearance == PlayerHudAppearance.Blur, playerVm.IsBlurHud);
    }

    [Fact]
    public async Task ChangingEitherSelection_DoesNotDisturbTheOther()
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.LoadSettingsAsync();

        using var settingsVm = CreateSettingsViewModel(service);

        await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Minimal);
        Assert.Equal(PlayerHudAppearance.Transparent, settingsVm.PlayerHudAppearance);

        await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Tinted);
        Assert.Equal(PlayerHudStyle.Minimal, settingsVm.PlayerHudStyle);

        await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Classic);
        Assert.Equal(PlayerHudAppearance.Tinted, settingsVm.PlayerHudAppearance);
    }

    [Fact]
    public async Task ChangingHudStyleWhilePlaybackIsActive_UpdatesLiveHudImmediately()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var dispatcher = new QueuedTestDispatcherService();
        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, settingsService, dispatcher: dispatcher);
        using var settingsVm = CreateSettingsViewModel(settingsService, dispatcher: dispatcher);

        await playerVm.InitializeAsync(CreateDummyVideoFile("live_style_switch.mkv"));
        dispatcher.Flush();

        Assert.True(fakePlayer.IsPlaying);
        Assert.Equal(PlayerHudStyle.Minimal, playerVm.HudStyle);
        Assert.True(playerVm.IsMinimalHudVisible);
        Assert.False(playerVm.IsClassicHudVisible);

        await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Classic);
        dispatcher.Flush();

        Assert.Equal(PlayerHudStyle.Classic, playerVm.HudStyle);
        Assert.True(playerVm.IsClassicHudVisible);
        Assert.False(playerVm.IsMinimalHudVisible);

        // Appearance stays as it was when only the style changed.
        Assert.Equal(PlayerHudAppearance.Tinted, playerVm.HudAppearance);

        await settingsVm.SetPlayerHudStyleAsync(PlayerHudStyle.Minimal);
        dispatcher.Flush();

        Assert.Equal(PlayerHudStyle.Minimal, playerVm.HudStyle);
        Assert.True(playerVm.IsMinimalHudVisible);
        Assert.False(playerVm.IsClassicHudVisible);
    }

    [Fact]
    public async Task SecondaryWindow_FollowsGlobalHudStyleAndKeepsItsOwnAppearanceOverride()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var dispatcher = new QueuedTestDispatcherService();
        using var mainPlayerVm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, dispatcher: dispatcher);
        using var secondaryPlayerVm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, dispatcher: dispatcher, canOverrideHudAppearance: true);

        secondaryPlayerVm.SetHudAppearanceOverride(PlayerHudAppearance.Tinted);

        await settingsService.UpdatePlayerHudStyleAsync(PlayerHudStyle.Minimal);
        await settingsService.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        dispatcher.Flush();

        // Style is global: both windows follow it.
        Assert.Equal(PlayerHudStyle.Minimal, mainPlayerVm.HudStyle);
        Assert.Equal(PlayerHudStyle.Minimal, secondaryPlayerVm.HudStyle);

        // Appearance keeps its existing per-window override rules.
        Assert.Equal(PlayerHudAppearance.Transparent, mainPlayerVm.HudAppearance);
        Assert.Equal(PlayerHudAppearance.Tinted, secondaryPlayerVm.HudAppearance);
        Assert.True(secondaryPlayerVm.IsHudAppearanceOverridden);

        secondaryPlayerVm.SetHudAppearanceOverride(null);
        Assert.Equal(PlayerHudAppearance.Transparent, secondaryPlayerVm.HudAppearance);
        Assert.Equal(PlayerHudStyle.Minimal, secondaryPlayerVm.HudStyle);
    }

    [Fact]
    public async Task HudStyleAndControlsVisibility_DriveWhichHudIsShown()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, hudTimer: fakeTimer);

        await vm.InitializeAsync(CreateDummyVideoFile("hud_visibility.mkv"));

        Assert.True(vm.IsControlsVisible);
        Assert.True(vm.IsMinimalHudVisible);
        Assert.False(vm.IsClassicHudVisible);

        // Auto-hide removes the HUD entirely, whichever style is selected.
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsClassicHudVisible);
        Assert.False(vm.IsMinimalHudVisible);

        vm.TriggerInteraction();
        Assert.True(vm.IsMinimalHudVisible);

        await settingsService.UpdatePlayerHudStyleAsync(PlayerHudStyle.Classic);
        fakeTimer.SimulateElapsed();

        Assert.False(vm.IsControlsVisible);
        Assert.False(vm.IsClassicHudVisible);

        vm.TriggerInteraction();
        Assert.True(vm.IsClassicHudVisible);
        Assert.False(vm.IsMinimalHudVisible);
    }

    [Fact]
    public async Task ChangingHudStyleDuringPlayback_DoesNotModifyPlaybackStateOrTimer()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var fakePlayer = new FakeVlcPlayerService();
        var fakeTimer = new FakeHudInactivityTimer();
        using var playerVm = CreatePlayerViewModel(fakePlayer, settingsService, hudTimer: fakeTimer);

        await playerVm.InitializeAsync(CreateDummyVideoFile("style_preserve_state.mkv"));
        fakePlayer.SimulateDurationChanged(600_000);
        fakePlayer.SimulatePositionChanged(125_000, 125_000f / 600_000f);
        playerVm.SetVolume(145);
        playerVm.SetPlaybackRate(1.5f);
        playerVm.OnToggleFullscreen();
        playerVm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(playerVm.IsControlsVisible);

        int resetsBefore = fakeTimer.StartOrResetCount;
        bool wasPlayingBefore = playerVm.IsPlaying;
        long posBefore = playerVm.PositionMs;
        double ratioBefore = playerVm.ProgressRatio;
        int volumeBefore = playerVm.Volume;
        bool mutedBefore = playerVm.IsMuted;
        float rateBefore = playerVm.PlaybackRate;
        bool fullscreenBefore = playerVm.IsFullscreen;

        await settingsService.UpdatePlayerHudStyleAsync(PlayerHudStyle.Minimal);
        await settingsService.UpdatePlayerHudStyleAsync(PlayerHudStyle.Classic);

        Assert.Equal(wasPlayingBefore, playerVm.IsPlaying);
        Assert.Equal(posBefore, playerVm.PositionMs);
        Assert.Equal(ratioBefore, playerVm.ProgressRatio, precision: 5);
        Assert.Equal(volumeBefore, playerVm.Volume);
        Assert.Equal(mutedBefore, playerVm.IsMuted);
        Assert.Equal(rateBefore, playerVm.PlaybackRate);
        Assert.Equal(fullscreenBefore, playerVm.IsFullscreen);
        Assert.False(playerVm.IsControlsVisible);
        Assert.Equal(resetsBefore, fakeTimer.StartOrResetCount);
        Assert.False(fakePlayer.StopCalled);
    }

    [Fact]
    public async Task NewlyOpenedVideo_AppliesPersistedHudStyle()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();
        await settingsService.UpdatePlayerHudStyleAsync(PlayerHudStyle.Minimal);

        // Fresh service instance represents an app restart with no explicit LoadSettingsAsync.
        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, restartedService);

        await playerVm.InitializeAsync(CreateDummyVideoFile("new_video_minimal.mkv"));

        Assert.Equal(PlayerHudStyle.Minimal, playerVm.HudStyle);
        Assert.True(playerVm.IsMinimalHudStyle);
        Assert.True(playerVm.IsMinimalHudVisible);
    }

    [Fact]
    public async Task UpdatingHudStyleBeforeLoad_PreservesExistingThemeSettingsOnDisk()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            "{\"ThemeValue\":0.2,\"ReducedMotion\":true,\"AmbientAnimationEnabled\":false,\"PlayerHudAppearance\":\"Transparent\"}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.UpdatePlayerHudStyleAsync(PlayerHudStyle.Minimal);

        var reloaded = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await reloaded.LoadSettingsAsync();

        Assert.Equal(PlayerHudStyle.Minimal, restored.PlayerHudStyle);
        Assert.Equal(PlayerHudAppearance.Transparent, restored.PlayerHudAppearance);
        Assert.Equal(0.2, restored.ThemeValue, precision: 2);
        Assert.True(restored.ReducedMotion);
        Assert.False(restored.AmbientAnimationEnabled);
    }

    [Fact]
    public async Task Commands_SelectHudStyleThroughSettingsViewModel()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        using var settingsVm = CreateSettingsViewModel(settingsService);

        settingsVm.SetMinimalHudStyleCommand.Execute(null);
        Assert.Equal(PlayerHudStyle.Minimal, settingsVm.PlayerHudStyle);

        settingsVm.SetClassicHudStyleCommand.Execute(null);
        Assert.Equal(PlayerHudStyle.Classic, settingsVm.PlayerHudStyle);
    }

    [Fact]
    public async Task DefaultHudSize_Is75PercentAndPersistsAcrossRestarts()
    {
        Assert.Equal(75, PlayerHudSizeHelper.Default);
        Assert.Equal(PlayerHudSizeHelper.Default, new ThemeSettings().PlayerHudSizePercent);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(75, loaded.PlayerHudSizePercent);

        using (var settingsVm = CreateSettingsViewModel(service))
        {
            Assert.Equal(75, settingsVm.PlayerHudSizePercent);
            Assert.Equal(75, settingsVm.PlayerHudSizeValue);
            Assert.Equal("75%", settingsVm.PlayerHudSizeDisplay);
            Assert.Contains("recommended default", settingsVm.PlayerHudSizeRecommendedHint);

            await settingsVm.SetPlayerHudSizeAsync(135);
            Assert.Equal(135, settingsVm.PlayerHudSizePercent);
            Assert.Equal("135%", settingsVm.PlayerHudSizeDisplay);
            Assert.Contains("Custom size", settingsVm.PlayerHudSizeRecommendedHint);
        }

        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await restartedService.LoadSettingsAsync();
        Assert.Equal(135, restored.PlayerHudSizePercent);
    }

    [Fact]
    public async Task ExistingSavedHudSize_IsPreservedInsteadOfResettingToDefault()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            "{\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":100}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(100, loaded.PlayerHudSizePercent);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(110)]
    [InlineData(150)]
    public async Task PreviouslySavedCustomHudSize_IsNeverOverwrittenByTheNewDefault(int savedSize)
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            SettingsFile,
            $"{{\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":{savedSize}}}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(savedSize, loaded.PlayerHudSizePercent);
    }

    [Fact]
    public void MinimalHud_TransportGroupMovesLeftWithoutChangingItsControlsOrFollowingLayout()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        int minimalHudStart = xaml.IndexOf("<Grid x:Name=\"MinimalHudRoot\"", StringComparison.Ordinal);
        int navigationStart = xaml.IndexOf("<StackPanel x:Name=\"PlaybackNavigationButtons\"", StringComparison.Ordinal);

        Assert.True(minimalHudStart >= 0, "The Minimal HUD must exist.");
        Assert.True(navigationStart > minimalHudStart, "The Minimal HUD must remain before the standalone navigation overlay.");

        var minimalHud = xaml.Substring(minimalHudStart, navigationStart - minimalHudStart);
        Assert.Contains("HorizontalAlignment=\"Center\"", minimalHud);
        Assert.Contains("VerticalAlignment=\"Bottom\"", minimalHud);
        Assert.Contains("Margin=\"24,0,24,30\"", minimalHud);
        Assert.Contains("MaxWidth=\"820\"", minimalHud);
        Assert.Contains("ScaleX=\"{x:Bind ViewModel.HudScale, Mode=OneWay}\"", minimalHud);
        Assert.Contains("ScaleY=\"{x:Bind ViewModel.HudScale, Mode=OneWay}\"", minimalHud);
        Assert.Contains("CornerRadius=\"20\"", minimalHud);
        Assert.Contains("Padding=\"16,6\"", minimalHud);

        int controlsComment = minimalHud.IndexOf("<!-- All controls sit directly on the same capsule surface. -->", StringComparison.Ordinal);
        int transportStart = minimalHud.IndexOf("<StackPanel Orientation=\"Horizontal\" Spacing=\"6\" VerticalAlignment=\"Center\">", StringComparison.Ordinal);
        Assert.True(controlsComment >= 0, "The single-row Minimal HUD controls must remain on the capsule surface.");
        Assert.True(transportStart > controlsComment, "The transport buttons must remain grouped in the Minimal HUD controls row.");
        int transportEnd = minimalHud.IndexOf("</StackPanel>", transportStart, StringComparison.Ordinal);
        Assert.True(transportEnd > transportStart, "The transport group must remain a bounded horizontal stack.");
        var transport = minimalHud.Substring(transportStart, transportEnd - transportStart);

        int ButtonStart(string command) => transport.IndexOf(
            "<Button Command=\"{x:Bind ViewModel." + command + ", Mode=OneWay}\"",
            StringComparison.Ordinal);
        string GetButton(string command)
        {
            int start = ButtonStart(command);
            Assert.True(start >= 0, $"The {command} transport button must exist.");
            int end = transport.IndexOf("</Button>", start, StringComparison.Ordinal);
            Assert.True(end > start, $"The {command} transport button must be complete.");
            return transport.Substring(start, end + "</Button>".Length - start);
        }

        int rewindIndex = ButtonStart("SeekBackwardCommand");
        int playPauseIndex = ButtonStart("PlayPauseCommand");
        int forwardIndex = ButtonStart("SeekForwardCommand");
        Assert.True(rewindIndex >= 0 && rewindIndex < playPauseIndex && playPauseIndex < forwardIndex,
            "Transport order must remain rewind, play/pause, then forward.");
        Assert.Equal(3, CountOccurrences(transport, "<Button "));

        var rewind = GetButton("SeekBackwardCommand");
        Assert.Contains("Width=\"30\" Height=\"30\" CornerRadius=\"15\"", rewind);
        Assert.Contains("Glyph=\"&#xEE35;\" FontSize=\"14\"", rewind);
        Assert.Contains("<ScaleTransform ScaleX=\"-1\" />", rewind);

        var playPause = GetButton("PlayPauseCommand");
        Assert.Contains("Width=\"36\" Height=\"36\" CornerRadius=\"18\"", playPause);
        Assert.Contains("Glyph=\"{x:Bind ViewModel.PlayPauseGlyph, Mode=OneWay}\"", playPause);
        Assert.Contains("FontSize=\"18\"", playPause);

        var forward = GetButton("SeekForwardCommand");
        Assert.Contains("Width=\"30\" Height=\"30\" CornerRadius=\"15\"", forward);
        Assert.Contains("Glyph=\"&#xEE35;\" FontSize=\"14\"", forward);
        Assert.DoesNotContain("ScaleTransform", forward);

        Assert.Contains("<Rectangle Width=\"35\" Height=\"18\" Fill=\"Transparent\"", minimalHud);
        Assert.Contains("<Rectangle Width=\"1\" Height=\"18\" Fill=\"#32FFFFFF\" VerticalAlignment=\"Center\" Margin=\"40,0,0,0\" />", minimalHud);
        Assert.Contains("Width=\"62\" Height=\"26\"", minimalHud);
        Assert.Contains("Width=\"30\"", minimalHud);
        Assert.Contains("TextAlignment=\"Right\"", minimalHud);
        Assert.Contains("Width=\"32\"", minimalHud);
        Assert.Contains("TextAlignment=\"Center\"", minimalHud);
        Assert.Contains("Width=\"28\" Height=\"28\" CornerRadius=\"14\"", minimalHud);
    }

    [Fact]
    public void PlaybackNavigationIcons_AreStandaloneAtTopLeftAndPreserveVisibilityRules()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        int minimalHudStart = xaml.IndexOf("<Grid x:Name=\"MinimalHudRoot\"", StringComparison.Ordinal);
        int navigationStart = xaml.IndexOf("<StackPanel x:Name=\"PlaybackNavigationButtons\"", StringComparison.Ordinal);
        int nextOverlayStart = xaml.IndexOf("<!-- ================= NEXT EPISODE ACTION", StringComparison.Ordinal);

        Assert.True(minimalHudStart >= 0, "The Minimal HUD must exist.");
        Assert.True(navigationStart > minimalHudStart, "Navigation must be outside and after the bottom HUD root.");
        Assert.True(nextOverlayStart > navigationStart, "Navigation must remain a separate top-level overlay.");

        var navigation = xaml.Substring(navigationStart, nextOverlayStart - navigationStart);
        Assert.Contains("HorizontalAlignment=\"Left\"", navigation);
        Assert.Contains("VerticalAlignment=\"Top\"", navigation);
        Assert.Contains("Visibility=\"{x:Bind ViewModel.IsControlsVisible, Mode=OneWay}\"", navigation);
        Assert.Contains("Spacing=\"8\"", navigation);
        Assert.Equal(2, CountOccurrences(navigation, "Width=\"32\" Height=\"32\""));
        Assert.Contains("Glyph=\"&#xE72B;\" FontSize=\"16\"", navigation);
        Assert.Contains("Glyph=\"&#xE80F;\" FontSize=\"15\"", navigation);
        Assert.Equal(2, CountOccurrences(navigation, "HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\""));
        Assert.DoesNotContain("<Border", navigation);
        Assert.DoesNotContain("<TextBlock", navigation);
        Assert.Contains("Command=\"{x:Bind ViewModel.BackCommand, Mode=OneWay}\"", navigation);
        Assert.Contains("Command=\"{x:Bind ViewModel.NavigateHomeCommand, Mode=OneWay}\"", navigation);
        Assert.Contains("FontSize=\"15\"", navigation);
        Assert.DoesNotContain("BackButtonBorder", navigation);
        Assert.DoesNotContain("HomeButtonBorder", navigation);

        var minimalHud = xaml.Substring(minimalHudStart, navigationStart - minimalHudStart);
        Assert.DoesNotContain("MinimalBackButton", minimalHud);
        Assert.DoesNotContain("MinimalHomeButton", minimalHud);
        Assert.DoesNotContain("ViewModel.BackCommand", minimalHud);
        Assert.DoesNotContain("ViewModel.NavigateHomeCommand", minimalHud);

        var codeBehind = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml.cs"));
        int secondaryLayoutStart = codeBehind.IndexOf("public void UseSecondaryWindowLayout()", StringComparison.Ordinal);
        Assert.True(secondaryLayoutStart >= 0, "The secondary-window layout rule must remain in place.");
        int secondaryLayoutEnd = codeBehind.IndexOf("    /// <summary>", secondaryLayoutStart, StringComparison.Ordinal);
        Assert.True(secondaryLayoutEnd > secondaryLayoutStart, "The secondary-window layout method must be bounded.");
        var secondaryLayout = codeBehind.Substring(secondaryLayoutStart, secondaryLayoutEnd - secondaryLayoutStart);
        Assert.Contains("BackButton.Visibility = Visibility.Collapsed;", secondaryLayout);
        Assert.Contains("HomeButton.Visibility = Visibility.Collapsed;", secondaryLayout);
        Assert.DoesNotContain("Close(", secondaryLayout);
    }

    [Fact]
    public void NextEpisodeAction_IsBottomRightAndKeepsAppearanceIndependentOfHudVisibility()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        int buttonStart = xaml.IndexOf("<Button x:Name=\"NextEpisodeButton\"", StringComparison.Ordinal);
        int flyoutStart = xaml.IndexOf("<!-- ================= 6. LIQUID GLASS FLYOUT MENUS", StringComparison.Ordinal);

        Assert.True(buttonStart >= 0, "The standalone Next Episode action must exist.");
        Assert.True(flyoutStart > buttonStart, "Next Episode must remain a standalone player overlay.");
        var button = xaml.Substring(buttonStart, flyoutStart - buttonStart);
        Assert.Contains("HorizontalAlignment=\"Right\"", button);
        Assert.Contains("VerticalAlignment=\"Bottom\"", button);
        Assert.Contains("ViewModel.IsNextEpisodeButtonVisible", button);
        Assert.Contains("ViewModel.PlayNextEpisodeCommand", button);
        Assert.DoesNotContain("IsControlsVisible", button);
        Assert.Contains("AutomationProperties.Name=\"Play Next Episode\"", button);

        var codeBehind = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml.cs"));
        int appearanceStart = codeBehind.IndexOf("private void ApplyHudAppearance", StringComparison.Ordinal);
        int appearanceEnd = codeBehind.IndexOf("private void UpdateMinimalHudVisibility", appearanceStart, StringComparison.Ordinal);
        Assert.True(appearanceEnd > appearanceStart, "HUD appearance application must remain bounded.");
        var appearance = codeBehind.Substring(appearanceStart, appearanceEnd - appearanceStart);
        Assert.Equal(3, CountOccurrences(appearance, "NextEpisodeBorder"));
    }

    [Fact]
    public void RecommendedSettingsLabel_IsOnThe75PercentDefault()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/SettingsView.xaml"));
        var sizeCardIndex = xaml.IndexOf("<!-- HUD Size Card -->", StringComparison.Ordinal);
        Assert.True(sizeCardIndex >= 0, "The HUD Size card must exist in Settings.");

        var sizeCard = xaml.Substring(sizeCardIndex);
        Assert.Contains("Text=\"Recommended 75%\"", sizeCard);
        Assert.Contains("PlayerHudSizeRecommendedHint", sizeCard);
        Assert.Contains("New installations start at the recommended 75%", sizeCard);
        Assert.Contains("Text=\"50%\"", sizeCard);
        Assert.Contains("Text=\"150%\"", sizeCard);
    }

    [Fact]
    public void ClassicHud_UsesTheConfiguredHudSizeScale()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        int classicStart = xaml.IndexOf("<Grid x:Name=\"ClassicHudRoot\"", StringComparison.Ordinal);
        int minimalStart = xaml.IndexOf("<!-- ================= 5.1 MINIMAL HUD", StringComparison.Ordinal);

        Assert.True(classicStart >= 0, "The Classic HUD must exist.");
        Assert.True(minimalStart > classicStart, "The Classic HUD must remain before the Minimal HUD.");
        var classic = xaml.Substring(classicStart, minimalStart - classicStart);

        Assert.Contains("RenderTransformOrigin=\"0.5,0.5\"", classic);
        Assert.Contains("ScaleX=\"{x:Bind ViewModel.HudScale, Mode=OneWay}\"", classic);
        Assert.Contains("ScaleY=\"{x:Bind ViewModel.HudScale, Mode=OneWay}\"", classic);
    }

    [Fact]
    public void TrackMenus_UseSharedAppearanceBrushesAndAnimatedVisibility()
    {
        var xaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        int subtitleStart = xaml.IndexOf("<Border x:Name=\"SubtitleMenuPanel\"", StringComparison.Ordinal);
        int audioStart = xaml.IndexOf("<Border x:Name=\"AudioMenuPanel\"", StringComparison.Ordinal);
        Assert.True(subtitleStart >= 0 && audioStart > subtitleStart, "Both track menus must exist.");

        var subtitle = xaml.Substring(subtitleStart, audioStart - subtitleStart);
        Assert.Contains("CornerRadius=\"18\"", subtitle);
        Assert.Contains("Visibility=\"Collapsed\"", subtitle);
        Assert.DoesNotContain("IsSubtitleMenuOpen", subtitle);

        int audioEnd = xaml.IndexOf("<!-- C. InSight", audioStart, StringComparison.Ordinal);
        Assert.True(audioEnd > audioStart, "The audio menu must be bounded.");
        var audio = xaml.Substring(audioStart, audioEnd - audioStart);
        Assert.Contains("CornerRadius=\"18\"", audio);
        Assert.Contains("Visibility=\"Collapsed\"", audio);
        Assert.DoesNotContain("IsAudioMenuOpen", audio);

        Assert.Contains("x:Key=\"TrackMenuItemStyle\"", xaml);
        Assert.Equal(2, CountOccurrences(xaml, "<Button Style=\"{StaticResource TrackMenuItemStyle}\""));
        Assert.Equal(2, CountOccurrences(xaml, "Opacity=\"{x:Bind SelectedDotOpacity}\""));
        Assert.Equal(2, CountOccurrences(xaml, "Opacity=\"{x:Bind SelectedLabelOpacity}\""));

        var codeBehind = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml.cs"));
        Assert.Contains("ApplyTrackMenuAppearance", codeBehind);
        Assert.Contains("LiquidGlassFlyoutSurfaceBrush", codeBehind);
        Assert.Contains("HudTintedPillBrush", codeBehind);
        Assert.Contains("HudTintedPillBorderBrush", codeBehind);
        Assert.Contains("UpdateTrackMenuAnimation", codeBehind);
    }

    [Fact]
    public void MainPlaybackHudSurfacesAreNotTaggedAsTrackMenuSurfaceButtons()
    {
        var playerXaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        foreach (var name in new[] { "PlayPauseSurfaceBorder", "VolumeControlBorder", "SpeedControlBorder" })
        {
            int elementStart = playerXaml.IndexOf($"<Border x:Name=\"{name}\"", StringComparison.Ordinal);
            Assert.True(elementStart >= 0, $"The {name} playback surface must exist.");
            int openingTagEnd = playerXaml.IndexOf('>', elementStart);
            Assert.True(openingTagEnd > elementStart, $"The {name} opening tag must be complete.");
            Assert.DoesNotContain("Tag=\"HudSurface\"", playerXaml.Substring(elementStart, openingTagEnd - elementStart));
        }
    }

    [Fact]
    public void HudAppearanceSelectorOffersGlassTintedAndBlurWithNativeBackdropBlur()
    {
        var settingsXaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/SettingsView.xaml"));
        Assert.Equal(3, CountOccurrences(settingsXaml, "GroupName=\"PlayerHudAppearanceGroup\""));
        Assert.Contains("AutomationProperties.Name=\"Glass\"", settingsXaml);
        Assert.Contains("AutomationProperties.Name=\"Tinted\"", settingsXaml);
        Assert.Contains("AutomationProperties.Name=\"Blur\"", settingsXaml);
        Assert.DoesNotContain("AutomationProperties.Name=\"Liquid Glass\"", settingsXaml);
        int glassOptionIndex = settingsXaml.IndexOf("x:Name=\"TransparentHudRadioButton\"", StringComparison.Ordinal);
        int tintedOptionIndex = settingsXaml.IndexOf("x:Name=\"TintedHudRadioButton\"", StringComparison.Ordinal);
        int blurOptionIndex = settingsXaml.IndexOf("x:Name=\"BlurHudRadioButton\"", StringComparison.Ordinal);
        Assert.True(glassOptionIndex >= 0 && glassOptionIndex < tintedOptionIndex && tintedOptionIndex < blurOptionIndex);

        var playerXaml = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml"));
        Assert.Equal(2, CountOccurrences(playerXaml, "MenuFlyoutItem Text=\"Glass\""));
        Assert.Equal(2, CountOccurrences(playerXaml, "MenuFlyoutItem Text=\"Tinted\""));
        Assert.Equal(2, CountOccurrences(playerXaml, "MenuFlyoutItem Text=\"Blur\""));

        int menuSearchIndex = 0;
        int verifiedAppearanceMenus = 0;
        while ((menuSearchIndex = playerXaml.IndexOf("<MenuFlyout>", menuSearchIndex, StringComparison.Ordinal)) >= 0)
        {
            int menuEnd = playerXaml.IndexOf("</MenuFlyout>", menuSearchIndex, StringComparison.Ordinal);
            Assert.True(menuEnd > menuSearchIndex, "Every player appearance menu must be complete.");
            var menu = playerXaml.Substring(menuSearchIndex, menuEnd - menuSearchIndex);
            if (menu.Contains("OnSetBlurHudAppearanceClicked", StringComparison.Ordinal))
            {
                int glassIndex = menu.IndexOf("Text=\"Glass\"", StringComparison.Ordinal);
                int tintedIndex = menu.IndexOf("Text=\"Tinted\"", StringComparison.Ordinal);
                int blurIndex = menu.IndexOf("Text=\"Blur\"", StringComparison.Ordinal);
                Assert.True(glassIndex >= 0 && glassIndex < tintedIndex && tintedIndex < blurIndex,
                    "Per-window appearance choices must be ordered Glass, Tinted, Blur.");
                verifiedAppearanceMenus++;
            }

            menuSearchIndex = menuEnd + "</MenuFlyout>".Length;
        }

        Assert.Equal(2, verifiedAppearanceMenus);

        var brushSource = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/HudBackdropBlurBrush.cs"));
        brushSource = brushSource.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("XamlCompositionBrushBase", brushSource);
        Assert.Contains("GaussianBlurEffect", brushSource);
        Assert.Contains("CreateBackdropBrush", brushSource);
        Assert.Contains("OnDisconnected()", brushSource);
        Assert.Contains("ReleaseCompositionResources", brushSource);
        Assert.Contains("CreateColorBrush(FallbackColor)", brushSource);
        Assert.Contains("ReleaseCompositionResources();\n                CreateCompositionBrush();", brushSource);

        var codeBehind = File.ReadAllText(FindRepositoryFile("src/MovieTime.App/Views/PlayerView.xaml.cs"));
        Assert.Contains("TimelineBlurSurface.Visibility", codeBehind);
        Assert.Contains("MinimalTimelineBlurSurface.Visibility", codeBehind);
        Assert.Contains("InfoPanel.Background", codeBehind);
        Assert.Contains("InfoPanel.Background = isBlur", codeBehind);
        Assert.Contains("ApplyTrackMenuSurfaceButtons", codeBehind);
        Assert.Contains("var buttonSurface = appearance == PlayerHudAppearance.Blur", codeBehind);
    }

    [Fact]
    public void PlayerTrackInfo_SelectionIndicatorsDistinguishActiveAndInactiveTracks()
    {
        var active = new PlayerTrackInfo(1, "English 5.1", "en", IsSelected: true);
        var inactive = new PlayerTrackInfo(2, "Commentary", "en", IsSelected: false);

        Assert.Equal(1.0, active.SelectedDotOpacity);
        Assert.Equal(0.28, inactive.SelectedDotOpacity);
        Assert.Equal(1.0, active.SelectedLabelOpacity);
        Assert.Equal(0.82, inactive.SelectedLabelOpacity);
        Assert.Equal("en", active.LanguageLabel);
        Assert.Equal(string.Empty, new PlayerTrackInfo(-1, "Off", "None", true).LanguageLabel);
        Assert.Equal(string.Empty, new PlayerTrackInfo(2, "Commentary", "Unknown", false).LanguageLabel);
    }

    private static int CountOccurrences(string value, string fragment)
    {
        int count = 0;
        int index = 0;
        while ((index = value.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }

        return count;
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("Could not locate " + relativePath + " from the test output directory.");
    }

    [Theory]
    [InlineData(-25, 50)]
    [InlineData(52, 50)]
    [InlineData(53, 55)]
    [InlineData(147, 145)]
    [InlineData(148, 150)]
    [InlineData(999, 150)]
    public async Task HudSize_ClampsAndQuantizesToFivePercentSteps(int requested, int expected)
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.UpdatePlayerHudSizeAsync(requested);

        Assert.Equal(expected, service.CurrentSettings.PlayerHudSizePercent);
        Assert.Equal(expected, PlayerHudSizeHelper.Sanitize(requested));
    }

    [Fact]
    public void HudSize_NonFiniteValuesFallBackToDefault()
    {
        Assert.Equal(75, PlayerHudSizeHelper.Sanitize(double.NaN));
        Assert.Equal(75, PlayerHudSizeHelper.Sanitize(double.PositiveInfinity));
        Assert.Equal(75, PlayerHudSizeHelper.Sanitize(double.NegativeInfinity));
    }

    [Theory]
    [InlineData(50, 0.5)]
    [InlineData(100, 1.0)]
    [InlineData(150, 1.5)]
    public async Task HudSize_ScalesHudFromOneSharedScaleAt50_100_150(int sizePercent, double expectedScale)
    {
        // Every HUD element is scaled by the one shared HudScale, so no element keeps its own size.
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();
        await settingsService.UpdatePlayerHudSizeAsync(sizePercent);

        using var playerVm = CreatePlayerViewModel(new FakeVlcPlayerService(), settingsService);

        Assert.Equal(sizePercent, playerVm.HudSizePercent);
        Assert.Equal(expectedScale, playerVm.HudScale, precision: 2);
    }

    [Theory]
    [InlineData("{\"ThemeValue\":0.4,\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":\"invalid\"}", 75)]
    [InlineData("{\"ThemeValue\":0.4,\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":null}", 75)]
    [InlineData("{\"ThemeValue\":0.4,\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":{}}", 75)]
    [InlineData("{\"ThemeValue\":0.4,\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":52}", 50)]
    [InlineData("{\"ThemeValue\":0.4,\"PlayerHudAppearance\":\"Transparent\",\"PlayerHudStyle\":\"Minimal\",\"PlayerHudSizePercent\":999}", 150)]
    public async Task InvalidHudSizeSettings_FallBackSafelyWithoutLosingOtherSettings(string json, int expectedSize)
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(SettingsFile, json);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(expectedSize, loaded.PlayerHudSizePercent);
        Assert.Equal(PlayerHudAppearance.Transparent, loaded.PlayerHudAppearance);
        Assert.Equal(PlayerHudStyle.Minimal, loaded.PlayerHudStyle);
        Assert.Equal(0.4, loaded.ThemeValue, precision: 2);
    }

    [Fact]
    public async Task HudSize_UpdatesAllPlaybackWindowsLiveWithoutChangingAppearanceOrPlaybackState()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var dispatcher = new QueuedTestDispatcherService();
        var mainPlayer = new FakeVlcPlayerService();
        var mainTimer = new FakeHudInactivityTimer();
        using var mainPlayerVm = CreatePlayerViewModel(
            mainPlayer, settingsService, hudTimer: mainTimer, dispatcher: dispatcher);
        using var secondaryPlayerVm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, dispatcher: dispatcher, canOverrideHudAppearance: true);
        using var settingsVm = CreateSettingsViewModel(settingsService, dispatcher);

        await mainPlayerVm.InitializeAsync(CreateDummyVideoFile("hud_size_live_main.mkv"));
        await secondaryPlayerVm.InitializeAsync(CreateDummyVideoFile("hud_size_live_secondary.mkv"));
        mainPlayer.SimulateDurationChanged(600_000);
        mainPlayer.SimulatePositionChanged(125_000, 125_000f / 600_000f);
        mainPlayerVm.SetVolume(145);
        mainPlayerVm.SetPlaybackRate(1.5f);
        dispatcher.Flush();

        bool wasPlaying = mainPlayerVm.IsPlaying;
        long positionBefore = mainPlayerVm.PositionMs;
        int volumeBefore = mainPlayerVm.Volume;
        float rateBefore = mainPlayerVm.PlaybackRate;
        int timerResetsBefore = mainTimer.StartOrResetCount;

        await settingsVm.SetPlayerHudSizeAsync(137);
        dispatcher.Flush();

        Assert.Equal(135, settingsVm.PlayerHudSizePercent);
        Assert.Equal(135, mainPlayerVm.HudSizePercent);
        Assert.Equal(1.35, mainPlayerVm.HudScale, precision: 2);
        Assert.Equal(135, secondaryPlayerVm.HudSizePercent);
        Assert.Equal(1.35, secondaryPlayerVm.HudScale, precision: 2);
        Assert.Equal(PlayerHudAppearance.Tinted, mainPlayerVm.HudAppearance);
        Assert.Equal(PlayerHudStyle.Minimal, mainPlayerVm.HudStyle);
        Assert.Equal(wasPlaying, mainPlayerVm.IsPlaying);
        Assert.Equal(positionBefore, mainPlayerVm.PositionMs);
        Assert.Equal(volumeBefore, mainPlayerVm.Volume);
        Assert.Equal(rateBefore, mainPlayerVm.PlaybackRate);
        Assert.Equal(timerResetsBefore, mainTimer.StartOrResetCount);
        Assert.False(mainPlayer.StopCalled);
    }

    private sealed class StubHudLibraryManagerService : IMLibraryManagerService
    {
        public Task<IReadOnlyList<RegisteredMLibrary>> GetRegisteredLibrariesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RegisteredMLibrary>>(Array.Empty<RegisteredMLibrary>());

        public IReadOnlyList<DriveStorageInfo> GetAvailableDrives()
            => Array.Empty<DriveStorageInfo>();

        public Task<MLibraryRegistrationPreview> PreviewDriveRegistrationAsync(string driveName, CancellationToken cancellationToken = default)
            => Task.FromResult(new MLibraryRegistrationPreview { DriveLetter = driveName });

        public Task<RegisteredMLibrary> RegisterDriveLibraryAsync(string driveName, bool createFolder = false, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<RegisteredMLibrary> RegisterCustomLibraryPathAsync(string customPath, bool createFolder = false, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> RemoveLibraryAsync(int id, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> SetLibraryEnabledAsync(int id, bool isEnabled, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<LibraryImportResult> ScanLibrariesAsync(IReadOnlyList<int>? libraryIds = null, IProgress<LibraryImportProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new LibraryImportResult());
    }
}
