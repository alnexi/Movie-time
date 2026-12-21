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

public sealed class PlayerHudAppearanceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly StoragePathService _storagePathService;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly PlaybackProgressRepository _progressRepository;

    public PlayerHudAppearanceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "HudAppearanceTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_hud_appearance.db");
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

    [Fact]
    public async Task DefaultHudAppearance_ShouldBeTintedAcrossServicesAndViewModels()
    {
        var settings = new ThemeSettings();
        Assert.Equal(PlayerHudAppearance.Tinted, settings.PlayerHudAppearance);

        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await settingsService.LoadSettingsAsync();
        Assert.Equal(PlayerHudAppearance.Tinted, loaded.PlayerHudAppearance);

        using var settingsVm = CreateSettingsViewModel(settingsService);
        Assert.Equal(PlayerHudAppearance.Tinted, settingsVm.PlayerHudAppearance);
        Assert.True(settingsVm.IsTintedHudSelected);
        Assert.False(settingsVm.IsTransparentHudSelected);
        Assert.Equal("Tinted", settingsVm.ActiveHudAppearanceDisplayName);

        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, settingsService);
        Assert.Equal(PlayerHudAppearance.Tinted, playerVm.HudAppearance);
        Assert.True(playerVm.IsTintedHud);
        Assert.False(playerVm.IsTransparentHud);

        // Reuse existing theme_settings.json; no extra configuration file created
        var configFiles = Directory.GetFiles(_storagePathService.ConfigDirectory, "*.json");
        Assert.Single(configFiles);
        Assert.Equal("theme_settings.json", Path.GetFileName(configFiles[0]));
    }

    [Fact]
    public async Task HudAppearance_PersistsTransparentAndTintedAcrossRestarts()
    {
        var firstService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await firstService.LoadSettingsAsync();
        await firstService.UpdateThemeValueAsync(0.25);
        await firstService.FlushPendingSavesAsync();

        using (var settingsVm = CreateSettingsViewModel(firstService))
        {
            await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
            Assert.Equal(PlayerHudAppearance.Transparent, settingsVm.PlayerHudAppearance);
            Assert.True(settingsVm.IsTransparentHudSelected);
            Assert.False(settingsVm.IsTintedHudSelected);
            Assert.Equal("Glass", settingsVm.ActiveHudAppearanceDisplayName);

            // Simulate WinUI radio uncheck setting false on the inactive/active option cleanly
            settingsVm.IsTransparentHudSelected = false;
            Assert.Equal(PlayerHudAppearance.Transparent, settingsVm.PlayerHudAppearance);
        }

        // Simulate app restart with fresh service & ViewModels
        var secondService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await secondService.LoadSettingsAsync();

        Assert.Equal(PlayerHudAppearance.Transparent, restored.PlayerHudAppearance);
        Assert.Equal(0.25, restored.ThemeValue, precision: 2);

        using var restoredSettingsVm = CreateSettingsViewModel(secondService);
        Assert.Equal(PlayerHudAppearance.Transparent, restoredSettingsVm.PlayerHudAppearance);
        Assert.True(restoredSettingsVm.IsTransparentHudSelected);
        Assert.False(restoredSettingsVm.IsTintedHudSelected);

        // Toggle back to Tinted and verify second restart restoration
        await restoredSettingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Tinted);
        var thirdService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restoredSecond = await thirdService.LoadSettingsAsync();
        Assert.Equal(PlayerHudAppearance.Tinted, restoredSecond.PlayerHudAppearance);
    }

    [Fact]
    public async Task BlurAppearance_PersistsAcrossRestartsAndUpdatesSettingsSelection()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        using (var settingsVm = CreateSettingsViewModel(settingsService))
        {
            await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Blur);
            Assert.True(settingsVm.IsBlurHudSelected);
            Assert.Equal("Blur", settingsVm.ActiveHudAppearanceDisplayName);
        }

        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await restartedService.LoadSettingsAsync();
        Assert.Equal(PlayerHudAppearance.Blur, restored.PlayerHudAppearance);

        using var restoredSettingsVm = CreateSettingsViewModel(restartedService);
        Assert.True(restoredSettingsVm.IsBlurHudSelected);
        Assert.False(restoredSettingsVm.IsGlassHudSelected);
    }

    [Fact]
    public async Task LegacyTransparentSettingRemainsGlassAndKeepsItsSerializedValue()
    {
        _storagePathService.EnsureDirectoriesCreated();
        var configPath = Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");
        await File.WriteAllTextAsync(configPath, "{\"PlayerHudAppearance\":\"Transparent\"}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(PlayerHudAppearance.Transparent, loaded.PlayerHudAppearance);
        Assert.Equal(PlayerHudAppearance.Transparent, PlayerHudAppearanceHelper.ParseOrDefault("Glass"));

        using var settingsVm = CreateSettingsViewModel(service);
        Assert.True(settingsVm.IsGlassHudSelected);
        Assert.Equal("Glass", settingsVm.ActiveHudAppearanceDisplayName);

        await service.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Blur);
        await service.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        var savedJson = await File.ReadAllTextAsync(configPath);
        Assert.Contains("\"PlayerHudAppearance\": \"Transparent\"", savedJson);
        Assert.Equal(2, (int)PlayerHudAppearance.Blur);
    }

    [Theory]
    [InlineData("{\"ThemeValue\":0.5}")]
    [InlineData("{\"ThemeValue\":0.5,\"PlayerHudAppearance\":\"UnknownMode\"}")]
    [InlineData("{\"ThemeValue\":0.5,\"PlayerHudAppearance\":999}")]
    [InlineData("{\"ThemeValue\":0.5,\"PlayerHudAppearance\":null}")]
    [InlineData("{\"ThemeValue\":0.5,\"PlayerHudAppearance\":{}}")]
    public async Task InvalidOrMissingHudAppearanceSetting_FallsBackSafelyToTintedWithoutLosingOtherSettings(string jsonPayload)
    {
        _storagePathService.EnsureDirectoriesCreated();
        var configPath = Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");
        await File.WriteAllTextAsync(configPath, jsonPayload);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.Equal(PlayerHudAppearance.Tinted, loaded.PlayerHudAppearance);
        Assert.Equal(0.5, loaded.ThemeValue, precision: 2);
    }

    [Fact]
    public async Task CorruptedJsonAndInvalidEnumCast_FallBackSafelyToTinted()
    {
        _storagePathService.EnsureDirectoriesCreated();
        var configPath = Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");
        await File.WriteAllTextAsync(configPath, "{ invalid json !!");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(PlayerHudAppearance.Tinted, loaded.PlayerHudAppearance);

        await service.UpdatePlayerHudAppearanceAsync((PlayerHudAppearance)42);
        Assert.Equal(PlayerHudAppearance.Tinted, service.CurrentSettings.PlayerHudAppearance);
    }

    [Fact]
    public async Task SwitchingAppearanceWhilePlaybackIsActive_UpdatesLiveHudImmediatelyViaDispatcher()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var dispatcher = new QueuedTestDispatcherService();
        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, settingsService, dispatcher: dispatcher);
        using var settingsVm = CreateSettingsViewModel(settingsService, dispatcher: dispatcher);

        var videoPath = CreateDummyVideoFile("live_switch.mkv");
        await playerVm.InitializeAsync(videoPath);
        dispatcher.Flush();

        Assert.True(fakePlayer.IsPlaying);
        Assert.Equal(PlayerHudAppearance.Tinted, playerVm.HudAppearance);

        // Switch to Transparent while playback is active
        await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        dispatcher.Flush();

        Assert.Equal(PlayerHudAppearance.Transparent, playerVm.HudAppearance);
        Assert.True(playerVm.IsTransparentHud);
        Assert.False(playerVm.IsTintedHud);

        await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Blur);
        dispatcher.Flush();
        Assert.Equal(PlayerHudAppearance.Blur, playerVm.HudAppearance);
        Assert.True(playerVm.IsBlurHud);

        // Switch back to Tinted while playback remains active
        await settingsVm.SetPlayerHudAppearanceAsync(PlayerHudAppearance.Tinted);
        dispatcher.Flush();

        Assert.Equal(PlayerHudAppearance.Tinted, playerVm.HudAppearance);
        Assert.True(playerVm.IsTintedHud);
        Assert.False(playerVm.IsTransparentHud);
    }

    [Fact]
    public async Task SecondaryWindowHudOverride_IsIsolatedAndCanResumeFollowingGlobalSetting()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var dispatcher = new QueuedTestDispatcherService();
        using var mainPlayerVm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, dispatcher: dispatcher);
        using var secondaryPlayerVm = CreatePlayerViewModel(
            new FakeVlcPlayerService(), settingsService, dispatcher: dispatcher, canOverrideHudAppearance: true);

        Assert.False(mainPlayerVm.CanOverrideHudAppearance);
        Assert.True(secondaryPlayerVm.CanOverrideHudAppearance);
        Assert.False(secondaryPlayerVm.IsHudAppearanceOverridden);

        secondaryPlayerVm.SetHudAppearanceOverride(PlayerHudAppearance.Blur);
        Assert.True(secondaryPlayerVm.IsHudAppearanceOverridden);

        await settingsService.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        dispatcher.Flush();

        Assert.Equal(PlayerHudAppearance.Transparent, mainPlayerVm.HudAppearance);
        Assert.Equal(PlayerHudAppearance.Blur, secondaryPlayerVm.HudAppearance);
        Assert.True(secondaryPlayerVm.IsBlurHud);
        Assert.True(secondaryPlayerVm.IsHudAppearanceOverridden);

        secondaryPlayerVm.SetHudAppearanceOverride(null);
        Assert.False(secondaryPlayerVm.IsHudAppearanceOverridden);
        Assert.Equal(PlayerHudAppearance.Transparent, secondaryPlayerVm.HudAppearance);
    }

    [Fact]
    public async Task NewlyOpenedVideo_AutomaticallyAppliesPersistedHudAppearance()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();
        await settingsService.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);

        // Construct fresh service instance representing app restart / fresh video session without prior explicit LoadSettingsAsync
        var restartedService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var fakePlayer = new FakeVlcPlayerService();
        using var playerVm = CreatePlayerViewModel(fakePlayer, restartedService);

        var videoPath = CreateDummyVideoFile("new_video.mp4");
        await playerVm.InitializeAsync(videoPath);

        Assert.Equal(PlayerHudAppearance.Transparent, playerVm.HudAppearance);
        Assert.True(playerVm.IsTransparentHud);
    }

    [Fact]
    public async Task UpdatingHudAppearanceBeforeLoad_PreservesExistingThemeSettingsOnDisk()
    {
        _storagePathService.EnsureDirectoriesCreated();
        var configPath = Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");
        await File.WriteAllTextAsync(configPath, "{\"ThemeValue\":0.2,\"ReducedMotion\":true,\"AmbientAnimationEnabled\":false}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);

        var reloaded = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await reloaded.LoadSettingsAsync();

        Assert.Equal(PlayerHudAppearance.Transparent, restored.PlayerHudAppearance);
        Assert.Equal(0.2, restored.ThemeValue, precision: 2);
        Assert.True(restored.ReducedMotion);
        Assert.False(restored.AmbientAnimationEnabled);
    }

    [Fact]
    public async Task ChangingHudAppearanceDuringPlayback_DoesNotModifyPlaybackStateOrTimer()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        var fakePlayer = new FakeVlcPlayerService();
        var fakeTimer = new FakeHudInactivityTimer();
        using var playerVm = CreatePlayerViewModel(fakePlayer, settingsService, hudTimer: fakeTimer);

        var videoPath = CreateDummyVideoFile("preserve_state.mkv");
        await playerVm.InitializeAsync(videoPath);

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

        await settingsService.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        await settingsService.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Tinted);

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

    [Theory]
    [InlineData(PlayerHudAppearance.Tinted)]
    [InlineData(PlayerHudAppearance.Transparent)]
    [InlineData(PlayerHudAppearance.Blur)]
    public async Task ExistingHudAutoHideAndControlsWorkIdenticallyInEveryAppearance(PlayerHudAppearance mode)
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();
        await settingsService.UpdatePlayerHudAppearanceAsync(mode);

        var fakePlayer = new FakeVlcPlayerService();
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreatePlayerViewModel(fakePlayer, settingsService, hudTimer: fakeTimer);

        var videoPath = CreateDummyVideoFile($"hud_behavior_{mode}.mkv");
        await vm.InitializeAsync(videoPath);
        fakePlayer.SimulateDurationChanged(200_000);

        Assert.Equal(mode, vm.HudAppearance);
        Assert.True(vm.IsControlsVisible);

        // Inactivity hides HUD
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        // Pointer/interaction reveals HUD and restarts 1000ms timer
        vm.TriggerInteraction();
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), fakeTimer.Interval);

        // All core playback controls work and keep HUD responsive
        vm.IncreaseVolume(10); // 110% (validates 0-200 range preserved)
        Assert.Equal(110, vm.Volume);
        vm.IncreaseSpeed(); // 1.1x (validates 0.1-2.0 range preserved)
        Assert.Equal(1.1f, vm.PlaybackRate);
        vm.SeekForwardCommand.Execute(null);
        Assert.Equal(10000L, fakePlayer.LastSeekRelativeDelta);
        vm.BeginControlInteraction();
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);
        vm.EndControlInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public async Task SettingsViewModel_PlayerTabNavigation_PreservesExistingTabIndices()
    {
        var settingsService = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await settingsService.LoadSettingsAsync();

        using var vm = CreateSettingsViewModel(settingsService);
        Assert.Equal(0, vm.SelectedTabIndex);
        Assert.True(vm.IsGeneralTabSelected);

        vm.SelectThemeTabCommand.Execute(null);
        Assert.Equal(1, vm.SelectedTabIndex);
        Assert.True(vm.IsThemeTabSelected);

        vm.SelectUpdatesTabCommand.Execute(null);
        Assert.Equal(2, vm.SelectedTabIndex);
        Assert.True(vm.IsUpdatesTabSelected);

        vm.SelectPlayerTabCommand.Execute(null);
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.True(vm.IsPlayerTabSelected);
        Assert.False(vm.IsGeneralTabSelected);
        Assert.False(vm.IsThemeTabSelected);
        Assert.False(vm.IsUpdatesTabSelected);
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
