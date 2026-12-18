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

/// <summary>
/// Coverage for the Floating Mini Player: its geometry, its window hit regions, its presentation state and
/// the settings that drive it.
/// </summary>
/// <remarks>
/// These tests run without a native window, so they verify the mini player's calculations, its state
/// transitions and its playback continuity. Native Windows window behaviour (always-on-top, borderless
/// chrome, dragging, resizing and DPI scaling across monitors) is not exercised here and is reported as
/// unverified in the changelog.
/// </remarks>
public sealed class MiniPlayerTests : IDisposable
{
    private static readonly MiniPlayerBounds WorkArea = new(0, 0, 1920, 1040);
    private const double Wide = 16.0 / 9.0;

    private readonly string _tempDir;
    private readonly StoragePathService _storagePathService;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly PlaybackProgressRepository _progressRepository;
    private readonly FakeVlcPlayerService _fakePlayer;
    private readonly FakeFilePickerService _fakePicker;

    public MiniPlayerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MiniPlayerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var dbPath = Path.Combine(_tempDir, "test_mini_player.db");
        _storagePathService = new StoragePathService(_tempDir);
        _databaseService = new DatabaseService(_storagePathService, NullLogger<DatabaseService>.Instance, dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _movieRepository = new MovieRepository(_databaseService);
        _mediaFileRepository = new MediaFileRepository(_databaseService);
        _progressRepository = new PlaybackProgressRepository(_databaseService);
        _fakePlayer = new FakeVlcPlayerService();
        _fakePicker = new FakeFilePickerService();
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
            // Best effort cleanup.
        }
    }

    private PlayerViewModel CreatePlayerViewModel(
        IVlcPlayerService? playerService = null,
        IThemeSettingsService? themeSettingsService = null,
        IHudInactivityTimer? hudTimer = null,
        QueuedTestDispatcherService? dispatcher = null)
    {
        return new PlayerViewModel(
            playerService ?? _fakePlayer,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance,
            dispatcher: dispatcher,
            filePickerService: _fakePicker,
            hudInactivityTimer: hudTimer,
            themeSettingsService: themeSettingsService);
    }

    private string CreateDummyVideoFile(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, "dummy-video");
        return path;
    }

    // ================= GEOMETRY =================

    [Fact]
    public void FitToAspect_KeepsTheVideosAspectRatio()
    {
        var bounds = MiniPlayerLayout.FitToAspect(480, 0, Wide);

        Assert.Equal(480, bounds.Width);
        Assert.Equal(270, bounds.Height);
        Assert.Equal(480.0 / 270.0, bounds.Width / (double)bounds.Height, precision: 2);
    }

    [Theory]
    [InlineData(21.0 / 9.0)]
    [InlineData(4.0 / 3.0)]
    [InlineData(1.0)]
    [InlineData(9.0 / 16.0)]
    public void FitToAspect_PreservesEverySupportedAspectRatio(double aspect)
    {
        var bounds = MiniPlayerLayout.FitToAspect(420, 0, aspect);

        Assert.True(bounds.Width >= 1);
        Assert.True(bounds.Height >= 1);
        Assert.Equal(bounds.Width / (double)bounds.Height, MiniPlayerLayout.SanitizeAspectRatio(aspect), precision: 1);
    }

    [Theory]
    [InlineData(-500)]
    [InlineData(1)]
    public void FitToAspect_NeverGoesBelowTheMinimumSize(int requestedWidth)
    {
        var bounds = MiniPlayerLayout.FitToAspect(requestedWidth, 0, Wide);

        Assert.True(bounds.Width >= MiniPlayerLayout.MinimumWidth);
        Assert.True(bounds.Height >= MiniPlayerLayout.MinimumHeight);
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(1200)]
    public void FitToAspect_NeverExceedsTheMaximumSize(int requestedWidth)
    {
        var bounds = MiniPlayerLayout.FitToAspect(requestedWidth, 0, Wide);

        Assert.True(bounds.Width <= MiniPlayerLayout.MaximumWidth);
        Assert.True(bounds.Height <= MiniPlayerLayout.MaximumHeight);
    }

    [Fact]
    public void FitToAspect_ReDerivesTheWidthWhenTheMaximumHeightBinds()
    {
        // A square video asked for at the maximum width would exceed the maximum height, so the width must
        // shrink to keep the picture undistorted.
        var bounds = MiniPlayerLayout.FitToAspect(2000, 0, 1.0);

        Assert.Equal(MiniPlayerLayout.MaximumHeight, bounds.Height);
        Assert.Equal(MiniPlayerLayout.MaximumHeight, bounds.Width);
        Assert.True(bounds.Width <= MiniPlayerLayout.MaximumWidth);
        Assert.Equal(1.0, bounds.Width / (double)bounds.Height, precision: 2);

        // An ultra-wide video never reaches the maximum height, so it is capped by width alone.
        var wide = MiniPlayerLayout.FitToAspect(2000, 0, 21.0 / 9.0);
        Assert.Equal(MiniPlayerLayout.MaximumWidth, wide.Width);
        Assert.True(wide.Height <= MiniPlayerLayout.MaximumHeight);
        Assert.Equal(21.0 / 9.0, wide.Width / (double)wide.Height, precision: 1);
    }

    [Fact]
    public void FitToAspect_AInvalidAspectRatioFallsBackToSixteenByNine()
    {
        var fromZero = MiniPlayerLayout.FitToAspect(480, 0, 0);
        var fromNaN = MiniPlayerLayout.FitToAspect(480, 0, double.NaN);
        var fromNegative = MiniPlayerLayout.FitToAspect(480, 0, -2);

        foreach (var bounds in new[] { fromZero, fromNaN, fromNegative })
        {
            Assert.Equal(480, bounds.Width);
            Assert.Equal(270, bounds.Height);
        }

        Assert.Equal(MiniPlayerLayout.DefaultAspectRatio, MiniPlayerLayout.GetAspectRatio(null, null));
        Assert.Equal(MiniPlayerLayout.DefaultAspectRatio, MiniPlayerLayout.GetAspectRatio(0, 1080));
        Assert.Equal(MiniPlayerLayout.DefaultAspectRatio, MiniPlayerLayout.GetAspectRatio(1920, 0));
        Assert.Equal(16.0 / 9.0, MiniPlayerLayout.GetAspectRatio(3840, 2160), precision: 3);
    }

    [Theory]
    [InlineData(MiniPlayerResizeEdge.Right, 40, 0, 520, 292)]
    [InlineData(MiniPlayerResizeEdge.Left, -40, 0, 520, 292)]
    public void ApplyResize_GrowsTheWindowAndKeepsTheAspectRatio(
        MiniPlayerResizeEdge edge,
        int widthDelta,
        int heightDelta,
        int expectedWidth,
        int expectedHeight)
    {
        var start = new MiniPlayerBounds(400, 300, 480, 270);

        var resized = MiniPlayerLayout.ApplyResize(start, edge, widthDelta, heightDelta, Wide);

        Assert.Equal(expectedWidth, resized.Width);
        Assert.Equal(expectedHeight, resized.Height);
        Assert.Equal(Wide, resized.Width / (double)resized.Height, precision: 1);
    }

    [Fact]
    public void ApplyResize_FromTheLeftEdgeKeepsTheOppositeCornerFixed()
    {
        var start = new MiniPlayerBounds(400, 300, 480, 270);

        var resized = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.Left, -40, 0, Wide);

        // Dragging the left edge outwards grows the window to the left; the right edge must not move.
        Assert.Equal(start.Right, resized.Right);
        Assert.True(resized.X < start.X);
        Assert.True(resized.Width > start.Width);
    }

    [Fact]
    public void ApplyResize_FromTheTopEdgeKeepsTheBottomEdgeFixed()
    {
        var start = new MiniPlayerBounds(400, 300, 480, 270);

        var resized = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.Top, 0, -27, Wide);

        Assert.Equal(start.Bottom, resized.Bottom);
        Assert.True(resized.Y < start.Y);
        Assert.True(resized.Height > start.Height);
    }

    [Fact]
    public void ApplyResize_FromACornerUsesTheDominantAxisAndStaysInLimits()
    {
        var start = new MiniPlayerBounds(400, 300, 480, 270);

        var huge = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.BottomRight, 5000, 5000, Wide);
        Assert.True(huge.Width <= MiniPlayerLayout.MaximumWidth);
        Assert.True(huge.Height <= MiniPlayerLayout.MaximumHeight);
        Assert.Equal(start.X, huge.X);
        Assert.Equal(start.Y, huge.Y);

        var tiny = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.TopLeft, -5000, -5000, Wide);
        Assert.True(tiny.Width >= MiniPlayerLayout.MinimumWidth);
        Assert.True(tiny.Height >= MiniPlayerLayout.MinimumHeight);
        Assert.Equal(start.Right, tiny.Right);
        Assert.Equal(start.Bottom, tiny.Bottom);
    }

    [Fact]
    public void ApplyResize_FromTheCompactDefaultKeepsTheAspectRatioAndLimits()
    {
        var start = MiniPlayerLayout.DefaultBounds(WorkArea, Wide);
        Assert.Equal(320, start.Width);
        Assert.Equal(180, start.Height);

        var grown = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.BottomRight, 160, 0, Wide);
        Assert.Equal(480, grown.Width);
        Assert.Equal(270, grown.Height);

        var shrunk = MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.BottomRight, -1000, 0, Wide);
        Assert.Equal(MiniPlayerLayout.MinimumWidth, shrunk.Width);
        Assert.Equal(MiniPlayerLayout.MinimumHeight, shrunk.Height);
        Assert.Equal(Wide, shrunk.Width / (double)shrunk.Height, precision: 1);
    }

    [Fact]
    public void RestoreOrDefault_KeepsTheUsersLastMiniPlayerSize()
    {
        var saved = new MiniPlayerBounds(1500, 800, 400, 225);

        var restored = MiniPlayerLayout.RestoreOrDefault(saved, WorkArea, Wide);

        Assert.Equal(1500, restored.X);
        Assert.Equal(800, restored.Y);
        Assert.Equal(400, restored.Width);
        Assert.Equal(225, restored.Height);
    }

    [Fact]
    public void ApplyResize_WithoutAnEdgeLeavesTheWindowAlone()
    {
        var start = new MiniPlayerBounds(400, 300, 480, 270);

        // A resize with no edge is not a resize, so nothing changes.
        Assert.Equal(start, MiniPlayerLayout.ApplyResize(start, MiniPlayerResizeEdge.None, 100, 100, Wide));

        // An empty starting window has nothing to resize from, so it stays empty rather than being invented.
        Assert.Equal(
            MiniPlayerBounds.Empty,
            MiniPlayerLayout.ApplyResize(MiniPlayerBounds.Empty, MiniPlayerResizeEdge.Right, 100, 0, Wide));
    }

    [Fact]
    public void DefaultBounds_SitsInsideTheWorkAreaAtTheBottomRight()
    {
        var bounds = MiniPlayerLayout.DefaultBounds(WorkArea, Wide);

        Assert.True(bounds.X >= WorkArea.X);
        Assert.True(bounds.Y >= WorkArea.Y);
        Assert.True(bounds.Right <= WorkArea.Right);
        Assert.True(bounds.Bottom <= WorkArea.Bottom);
        Assert.True(bounds.Right > WorkArea.X + (WorkArea.Width / 2), "The default position is on the right half of the screen.");
        Assert.True(bounds.Bottom > WorkArea.Y + (WorkArea.Height / 2), "The default position is on the lower half of the screen.");
        Assert.Equal(Wide, bounds.Width / (double)bounds.Height, precision: 1);
    }

    [Fact]
    public void DefaultBounds_IsOneThirdOfThePreviousDefaultSize()
    {
        // The previous mini player opened at 960x540 on a 1920-wide work area (two thirds of its
        // width). The redesigned mini player opens compact, at one third of those default dimensions.
        var bounds = MiniPlayerLayout.DefaultBounds(WorkArea, Wide);

        Assert.Equal(320, bounds.Width);
        Assert.Equal(180, bounds.Height);
        Assert.Equal(960 / 3, bounds.Width);
        Assert.Equal(540 / 3, bounds.Height);
    }

    [Fact]
    public void DefaultBounds_IsCompactRegardlessOfTheScreenSize()
    {
        var fullHd = MiniPlayerLayout.DefaultBounds(new MiniPlayerBounds(0, 0, 1920, 1040), Wide);
        var qhd = MiniPlayerLayout.DefaultBounds(new MiniPlayerBounds(0, 0, 2560, 1400), Wide);
        var ultrawide = MiniPlayerLayout.DefaultBounds(new MiniPlayerBounds(0, 0, 3440, 1400), Wide);

        foreach (var bounds in new[] { fullHd, qhd, ultrawide })
        {
            Assert.Equal(320, bounds.Width);
            Assert.Equal(180, bounds.Height);
        }
    }

    [Theory]
    [InlineData(4.0 / 3.0, 320, 240)]
    [InlineData(1.0, 320, 320)]
    [InlineData(21.0 / 9.0, 320, 137)]
    public void DefaultBounds_KeepsTheVideosAspectRatioAtTheCompactWidth(double aspect, int expectedWidth, int expectedHeight)
    {
        var bounds = MiniPlayerLayout.DefaultBounds(WorkArea, aspect);

        Assert.Equal(expectedWidth, bounds.Width);
        Assert.Equal(expectedHeight, bounds.Height);
        Assert.Equal(aspect, bounds.Width / (double)bounds.Height, precision: 1);
    }

    [Fact]
    public void DefaultBounds_FitsASmallAndAScaledWorkArea()
    {
        var smallScreen = new MiniPlayerBounds(0, 0, 1280, 680);

        var bounds = MiniPlayerLayout.DefaultBounds(smallScreen, Wide);

        Assert.True(bounds.Width <= smallScreen.Width);
        Assert.True(bounds.Height <= smallScreen.Height);
        Assert.True(bounds.Right <= smallScreen.Right);
        Assert.True(bounds.Bottom <= smallScreen.Bottom);
    }

    [Fact]
    public void ClampToWorkArea_KeepsTheWindowReachableWhenMovedOffScreen()
    {
        var farRight = new MiniPlayerBounds(5000, 400, 480, 270);
        var farLeft = new MiniPlayerBounds(-5000, 400, 480, 270);
        var farBelow = new MiniPlayerBounds(400, 5000, 480, 270);
        var farAbove = new MiniPlayerBounds(400, -5000, 480, 270);

        foreach (var moved in new[] { farRight, farLeft, farBelow, farAbove })
        {
            var clamped = MiniPlayerLayout.ClampToWorkArea(moved, WorkArea);

            Assert.True(clamped.Right - WorkArea.X >= MiniPlayerLayout.MinimumVisibleExtent,
                "At least a usable sliver of the mini player must remain on screen.");
            Assert.True(WorkArea.Right - clamped.X >= MiniPlayerLayout.MinimumVisibleExtent);
            Assert.True(clamped.Y >= WorkArea.Y, "The top edge never leaves the work area upwards.");
            Assert.True(clamped.Y <= WorkArea.Bottom - MiniPlayerLayout.MinimumVisibleExtent);
            Assert.Equal(moved.Width, clamped.Width);
            Assert.Equal(moved.Height, clamped.Height);
        }
    }

    [Fact]
    public void ClampToWorkArea_LeavesAWindowThatIsAlreadyInsideUntouched()
    {
        var inside = new MiniPlayerBounds(600, 400, 480, 270);

        Assert.Equal(inside, MiniPlayerLayout.ClampToWorkArea(inside, WorkArea));
        Assert.Equal(inside, MiniPlayerLayout.ClampToWorkArea(inside, MiniPlayerBounds.Empty));
        Assert.Equal(MiniPlayerBounds.Empty, MiniPlayerLayout.ClampToWorkArea(MiniPlayerBounds.Empty, WorkArea));
    }

    [Fact]
    public void RestoreOrDefault_UsesASavedPositionThatStillFitsItsMonitor()
    {
        var saved = new MiniPlayerBounds(120, 90, 480, 270);

        var restored = MiniPlayerLayout.RestoreOrDefault(saved, WorkArea, Wide);

        Assert.Equal(120, restored.X);
        Assert.Equal(90, restored.Y);
        Assert.Equal(480, restored.Width);
        Assert.Equal(270, restored.Height);
    }

    [Fact]
    public void RestoreOrDefault_FallsBackWhenTheSavedMonitorIsGone()
    {
        // A position saved on a second display that is no longer attached must not strand the window.
        var savedOnRemovedMonitor = new MiniPlayerBounds(3200, 400, 480, 270);

        var restored = MiniPlayerLayout.RestoreOrDefault(savedOnRemovedMonitor, WorkArea, Wide);

        Assert.True(restored.Right <= WorkArea.Right);
        Assert.True(restored.Bottom <= WorkArea.Bottom);
        Assert.True(restored.X >= WorkArea.X);
        Assert.NotEqual(savedOnRemovedMonitor.X, restored.X);
    }

    [Fact]
    public void SelectWorkArea_ChoosesTheMonitorHoldingMostOfTheWindow()
    {
        var left = new MiniPlayerBounds(0, 0, 1920, 1040);
        var right = new MiniPlayerBounds(1920, 0, 2560, 1400);
        var monitors = new[] { left, right };

        // Mostly on the right monitor.
        var onRight = new MiniPlayerBounds(1900, 200, 480, 270);
        Assert.Equal(right, MiniPlayerLayout.SelectWorkArea(onRight, monitors));

        // Mostly on the left monitor.
        var onLeft = new MiniPlayerBounds(1600, 200, 480, 270);
        Assert.Equal(left, MiniPlayerLayout.SelectWorkArea(onLeft, monitors));

        Assert.Equal(MiniPlayerBounds.Empty, MiniPlayerLayout.SelectWorkArea(onLeft, ReadOnlySpan<MiniPlayerBounds>.Empty));
    }

    [Fact]
    public void ResizeToAspect_KeepsTheTopLeftCorner()
    {
        var bounds = new MiniPlayerBounds(300, 200, 480, 270);

        var resized = MiniPlayerLayout.ResizeToAspect(bounds, 4.0 / 3.0);

        Assert.Equal(300, resized.X);
        Assert.Equal(200, resized.Y);
        Assert.Equal(360, resized.Height);
    }

    // ================= HIT REGIONS =================

    [Fact]
    public void HitTest_OverTheInteriorDragsTheWindow()
    {
        Assert.Equal(MiniPlayerResizeEdge.None, MiniPlayerHitTester.HitTest(240, 135, 480, 270));
        Assert.Equal(MiniPlayerResizeEdge.None, MiniPlayerHitTester.HitTest(120, 60, 480, 270));
    }

    [Theory]
    [InlineData(1, 135, MiniPlayerResizeEdge.Left)]
    [InlineData(479, 135, MiniPlayerResizeEdge.Right)]
    [InlineData(240, 1, MiniPlayerResizeEdge.Top)]
    [InlineData(240, 269, MiniPlayerResizeEdge.Bottom)]
    [InlineData(1, 1, MiniPlayerResizeEdge.TopLeft)]
    [InlineData(479, 1, MiniPlayerResizeEdge.TopRight)]
    [InlineData(1, 269, MiniPlayerResizeEdge.BottomLeft)]
    [InlineData(479, 269, MiniPlayerResizeEdge.BottomRight)]
    public void HitTest_AlongAnEdgeResizesFromThatEdge(double x, double y, MiniPlayerResizeEdge expected)
    {
        Assert.Equal(expected, MiniPlayerHitTester.HitTest(x, y, 480, 270));
    }

    [Fact]
    public void HitTest_IsSafeForMissingOrTinyWindowSizes()
    {
        Assert.Equal(MiniPlayerResizeEdge.None, MiniPlayerHitTester.HitTest(double.NaN, 10, 480, 270));
        Assert.Equal(MiniPlayerResizeEdge.None, MiniPlayerHitTester.HitTest(10, 10, 0, 0));
        Assert.NotEqual(MiniPlayerResizeEdge.None, MiniPlayerHitTester.HitTest(1, 1, 10, 10));
    }

    [Theory]
    [InlineData(MiniPlayerResizeEdge.Left, "SizeWestEast")]
    [InlineData(MiniPlayerResizeEdge.Top, "SizeNorthSouth")]
    [InlineData(MiniPlayerResizeEdge.TopLeft, "SizeNorthwestSoutheast")]
    [InlineData(MiniPlayerResizeEdge.TopRight, "SizeNortheastSouthwest")]
    [InlineData(MiniPlayerResizeEdge.None, "Arrow")]
    public void GetCursorName_MatchesEachResizeDirection(MiniPlayerResizeEdge edge, string expected)
    {
        Assert.Equal(expected, MiniPlayerHitTester.GetCursorName(edge));
    }

    // ================= PLAYBACK CONTINUITY =================

    [Fact]
    public async Task EnteringMiniPlayer_DoesNotRestartPlayback()
    {
        var vm = CreatePlayerViewModel();
        await vm.InitializeAsync(CreateDummyVideoFile("mini_enter.mkv"));
        _fakePlayer.SimulateDurationChanged(600_000);
        _fakePlayer.SimulatePositionChanged(125_000, 125_000f / 600_000f);
        vm.SetVolume(145);
        vm.SetPlaybackRate(1.5f);
        vm.SetAudioDelay(150);

        int openCountBefore = _fakePlayer.OpenMediaCallCount;
        int stopCountBefore = _fakePlayer.StopCallCount;
        long positionBefore = vm.PositionMs;
        double ratioBefore = vm.ProgressRatio;
        int volumeBefore = vm.Volume;
        float rateBefore = vm.PlaybackRate;
        bool wasPlaying = vm.IsPlaying;
        long audioDelayBefore = vm.AudioDelayMs;
        int audioTrackBefore = _fakePlayer.LastAudioTrackId;
        int subtitleTrackBefore = _fakePlayer.LastSubtitleTrackId;

        bool entered = vm.EnterMiniPlayer();

        // The window reports back once it has actually floated; the request alone does not claim it.
        Assert.True(entered);
        Assert.False(vm.IsMiniPlayerActive);
        vm.ApplyMiniPlayerState(true);
        Assert.True(vm.IsMiniPlayerActive);

        // Nothing about the session changed: same media, no reopen, no stop.
        Assert.Equal(openCountBefore, _fakePlayer.OpenMediaCallCount);
        Assert.Equal(stopCountBefore, _fakePlayer.StopCallCount);
        Assert.Equal(wasPlaying, vm.IsPlaying);
        Assert.Equal(positionBefore, vm.PositionMs);
        Assert.Equal(ratioBefore, vm.ProgressRatio, precision: 5);
        Assert.Equal(volumeBefore, vm.Volume);
        Assert.Equal(rateBefore, vm.PlaybackRate);
        Assert.Equal(audioDelayBefore, vm.AudioDelayMs);
        Assert.Equal(audioTrackBefore, _fakePlayer.LastAudioTrackId);
        Assert.Equal(subtitleTrackBefore, _fakePlayer.LastSubtitleTrackId);
    }

    [Fact]
    public async Task LeavingMiniPlayer_DoesNotRestartPlayback()
    {
        var vm = CreatePlayerViewModel();
        await vm.InitializeAsync(CreateDummyVideoFile("mini_exit.mkv"));
        _fakePlayer.SimulateDurationChanged(600_000);
        _fakePlayer.SimulatePositionChanged(200_000, 200_000f / 600_000f);
        vm.SetVolume(120);
        vm.SetPlaybackRate(0.8f);
        vm.EnterMiniPlayer();
        vm.ApplyMiniPlayerState(true);
        Assert.True(vm.IsMiniPlayerActive);

        int openCountBefore = _fakePlayer.OpenMediaCallCount;
        bool wasPlaying = vm.IsPlaying;

        bool exited = vm.ExitMiniPlayer();

        // The request is raised, and the state only clears once the window confirms it restored.
        Assert.True(exited);
        Assert.True(vm.IsMiniPlayerActive);
        vm.ApplyMiniPlayerState(false);
        Assert.False(vm.IsMiniPlayerActive);
        Assert.Equal(openCountBefore, _fakePlayer.OpenMediaCallCount);
        Assert.Equal(wasPlaying, vm.IsPlaying);
        Assert.Equal(200_000, vm.PositionMs);
        Assert.Equal(120, vm.Volume);
        Assert.Equal(0.8f, vm.PlaybackRate);
    }

    [Fact]
    public async Task MiniPlayer_RaisesTheWindowRequestOnlyForThisWindow()
    {
        var vm = CreatePlayerViewModel();
        await vm.InitializeAsync(CreateDummyVideoFile("mini_request.mkv"));

        var requests = new List<bool>();
        vm.MiniPlayerRequested += requests.Add;

        vm.EnterMiniPlayer();

        // The window is asked to float; the view model only reports the active state the window confirms.
        Assert.Equal(new[] { true }, requests);
        Assert.False(vm.IsMiniPlayerActive);

        vm.ApplyMiniPlayerState(true);
        Assert.True(vm.IsMiniPlayerActive);
        Assert.True(vm.IsMiniPlayerAvailable);
        Assert.Equal("\uE740", vm.MiniPlayerActionGlyph);

        vm.ToggleMiniPlayer();
        Assert.Equal(new[] { true, false }, requests);

        vm.ApplyMiniPlayerState(false);
        Assert.False(vm.IsMiniPlayerActive);
        Assert.Equal("\uE93C", vm.MiniPlayerActionGlyph);

        // Repeated guard calls do not emit requests.
        vm.ExitMiniPlayer();
        Assert.Equal(new[] { true, false }, requests);
    }

    [Fact]
    public async Task MiniPlayer_IsNotAvailableWhenThereIsNothingToPresent()
    {
        var vm = CreatePlayerViewModel();

        Assert.False(vm.IsMiniPlayerAvailable);

        var requests = new List<bool>();
        vm.MiniPlayerRequested += requests.Add;

        Assert.False(vm.EnterMiniPlayer());
        Assert.Empty(requests);
        Assert.False(vm.IsMiniPlayerActive);

        await vm.InitializeAsync(CreateDummyVideoFile("mini_available.mkv"));
        Assert.True(vm.IsMiniPlayerAvailable);
        Assert.True(vm.EnterMiniPlayer());
        Assert.Single(requests);
    }

    [Fact]
    public async Task MiniPlayer_EachPlaybackWindowIsIndependent()
    {
        var mainPlayer = new FakeVlcPlayerService();
        var secondaryPlayer = new FakeVlcPlayerService();
        var mainVm = CreatePlayerViewModel(mainPlayer);
        var secondaryVm = CreatePlayerViewModel(secondaryPlayer);

        await mainVm.InitializeAsync(CreateDummyVideoFile("mini_main.mkv"));
        await secondaryVm.InitializeAsync(CreateDummyVideoFile("mini_secondary.mkv"));

        Assert.True(mainVm.EnterMiniPlayer());
        mainVm.ApplyMiniPlayerState(true);

        Assert.True(mainVm.IsMiniPlayerActive);
        Assert.False(secondaryVm.IsMiniPlayerActive);

        // The other window keeps playing in its normal player, unaffected.
        Assert.True(secondaryVm.IsPlaying);
        Assert.True(secondaryVm.IsControlsVisible);
        Assert.False(secondaryPlayer.StopCalled);

        Assert.True(secondaryVm.EnterMiniPlayer());
        secondaryVm.ApplyMiniPlayerState(true);
        Assert.True(secondaryVm.IsMiniPlayerActive);

        Assert.True(mainVm.ExitMiniPlayer());
        mainVm.ApplyMiniPlayerState(false);
        Assert.False(mainVm.IsMiniPlayerActive);
        Assert.True(secondaryVm.IsMiniPlayerActive);

        Assert.Equal(1, mainPlayer.OpenMediaCallCount);
        Assert.Equal(1, secondaryPlayer.OpenMediaCallCount);
    }

    [Fact]
    public async Task StoppingPlayback_LeavesMiniPlayerMode()
    {
        var vm = CreatePlayerViewModel();
        await vm.InitializeAsync(CreateDummyVideoFile("mini_stop.mkv"));
        vm.EnterMiniPlayer();
        vm.ApplyMiniPlayerState(true);
        Assert.True(vm.IsMiniPlayerActive);

        var requests = new List<bool>();
        vm.MiniPlayerRequested += requests.Add;

        await vm.StopPlaybackAsync();

        Assert.False(vm.IsMiniPlayerActive);
        Assert.Equal(new[] { false }, requests);
    }

    [Fact]
    public async Task MiniPlayer_KeepsTheKeyboardFeedbackIndependentOfTheFloatingWindow()
    {
        var dispatcher = new QueuedTestDispatcherService();
        var timer = new FakeHudInactivityTimer();
        var vm = CreatePlayerViewModel(dispatcher: dispatcher, hudTimer: timer);

        await vm.InitializeAsync(CreateDummyVideoFile("mini_feedback.mkv"));
        vm.TriggerInteraction();
        vm.EnterMiniPlayer();
        vm.ApplyMiniPlayerState(true);
        dispatcher.Flush();

        // Volume and seek feedback still route through the compact indicator on the same session.
        vm.StepVolume(5);
        dispatcher.Flush();

        Assert.Equal(105, vm.Volume);
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal(HudFeedbackKind.Volume, vm.HudFeedbackKind);
        Assert.Equal("105%", vm.HudFeedbackText);
        Assert.True(vm.IsMiniPlayerActive);
    }

    [Fact]
    public async Task MiniPlayer_UsesTheMediasAspectRatioWhenItIsKnown()
    {
        var vm = CreatePlayerViewModel();

        // Unknown until the media resolves.
        Assert.Equal(MiniPlayerLayout.DefaultAspectRatio, vm.AspectRatioForMiniPlayer, precision: 3);

        var mediaFile = Path.Combine(_tempDir, "mini_aspect.mkv");
        File.WriteAllText(mediaFile, "dummy-video");

        // A 4:3 media file reports its own ratio, so the floating window keeps its shape.
        var id = await _mediaFileRepository.InsertAsync(new MovieTime.Core.Entities.MediaFile
        {
            FilePath = mediaFile,
            FileName = Path.GetFileName(mediaFile),
            FileExtension = Path.GetExtension(mediaFile),
            VideoWidth = 1440,
            VideoHeight = 1080
        });
        Assert.True(id > 0);

        await vm.InitializeAsync(mediaFile);

        Assert.Equal(1440.0 / 1080.0, vm.AspectRatioForMiniPlayer, precision: 3);
    }

    // ================= PRESENTATION AND LIFECYCLE =================

    [Fact]
    public void Presentation_CanEnterOnlyFromTheNormalPresentation()
    {
        var presentation = new MiniPlayerPresentation();

        Assert.True(presentation.CanEnter);
        Assert.False(presentation.IsMiniPlayerActive);
        Assert.True(presentation.IsOwnerAvailable);

        Assert.True(presentation.MarkEntered());
        Assert.True(presentation.IsMiniPlayerActive);
        Assert.False(presentation.CanEnter);

        // A repeated enter never opens a second mini player for the same session.
        Assert.False(presentation.MarkEntered());
        Assert.True(presentation.IsMiniPlayerActive);
    }

    [Theory]
    [InlineData(MiniPlayerExitReason.RestoreRequested)]
    [InlineData(MiniPlayerExitReason.MiniPlayerClosed)]
    [InlineData(MiniPlayerExitReason.PlaybackEnded)]
    [InlineData(MiniPlayerExitReason.PlaybackError)]
    public void Presentation_LeavingMiniRestoresToTheOriginalPlaybackWindow(MiniPlayerExitReason reason)
    {
        var presentation = new MiniPlayerPresentation();
        Assert.True(presentation.MarkEntered());

        var outcome = presentation.DecideExit(reason);

        // The original playback window stays open and available throughout, so the video returns to it.
        Assert.Equal(MiniPlayerExitOutcome.RestoreToOwner, outcome);
        Assert.False(presentation.IsMiniPlayerActive);
        Assert.True(presentation.IsOwnerAvailable);
        Assert.True(presentation.CanEnter);
    }

    [Fact]
    public void Presentation_SupportsRepeatedRestoreAndMiniTransitions()
    {
        var presentation = new MiniPlayerPresentation();

        for (var transition = 0; transition < 5; transition++)
        {
            Assert.True(presentation.MarkEntered());
            Assert.True(presentation.IsMiniPlayerActive);

            Assert.Equal(MiniPlayerExitOutcome.RestoreToOwner, presentation.DecideExit(MiniPlayerExitReason.RestoreRequested));
            Assert.False(presentation.IsMiniPlayerActive);
            Assert.True(presentation.CanEnter);
        }
    }

    [Fact]
    public void Presentation_ExitWithoutMiniPlayerDoesNothing()
    {
        var presentation = new MiniPlayerPresentation();

        Assert.Equal(MiniPlayerExitOutcome.None, presentation.DecideExit(MiniPlayerExitReason.RestoreRequested));
        Assert.Equal(MiniPlayerExitOutcome.None, presentation.DecideExit(MiniPlayerExitReason.MiniPlayerClosed));
        Assert.True(presentation.CanEnter);
    }

    [Theory]
    [InlineData(MiniPlayerExitReason.OwnerClosing)]
    [InlineData(MiniPlayerExitReason.ApplicationShutdown)]
    public void Presentation_ClosingTheOriginalWindowClosesTheMiniPlayerAndStops(MiniPlayerExitReason reason)
    {
        var presentation = new MiniPlayerPresentation();
        Assert.True(presentation.MarkEntered());

        var outcome = presentation.DecideExit(reason);

        // The original window is going away, so the mini player must not try to return the video to it.
        Assert.Equal(MiniPlayerExitOutcome.CloseMiniPlayerAndStop, outcome);
        Assert.False(presentation.IsMiniPlayerActive);
        Assert.False(presentation.IsOwnerAvailable);
        Assert.False(presentation.CanEnter);
        Assert.False(presentation.MarkEntered());
    }

    [Fact]
    public void Presentation_ClosingTheMiniPlayerAfterTheOriginalWindowStops()
    {
        var presentation = new MiniPlayerPresentation();
        Assert.True(presentation.MarkEntered());

        // The original playback window closes first, while the mini player is active.
        Assert.Equal(MiniPlayerExitOutcome.CloseMiniPlayerAndStop, presentation.DecideExit(MiniPlayerExitReason.OwnerClosing));

        // Nothing remains to restore to, so a later mini player close is a no-op rather than an error.
        Assert.Equal(MiniPlayerExitOutcome.None, presentation.DecideExit(MiniPlayerExitReason.MiniPlayerClosed));
        Assert.False(presentation.IsMiniPlayerActive);
    }

    [Fact]
    public void Presentation_OwnerClosingBeforeAnyMiniPlayerLeavesItUnavailable()
    {
        var presentation = new MiniPlayerPresentation();

        Assert.Equal(MiniPlayerExitOutcome.None, presentation.DecideExit(MiniPlayerExitReason.OwnerClosing));
        Assert.False(presentation.IsOwnerAvailable);
        Assert.False(presentation.CanEnter);
        Assert.False(presentation.MarkEntered());
    }

    [Fact]
    public void Presentation_EachPlaybackWindowIsIndependent()
    {
        var mainWindow = new MiniPlayerPresentation();
        var secondaryWindow = new MiniPlayerPresentation();

        Assert.True(mainWindow.MarkEntered());
        Assert.True(mainWindow.IsMiniPlayerActive);
        Assert.False(secondaryWindow.IsMiniPlayerActive);
        Assert.True(secondaryWindow.CanEnter);

        Assert.True(secondaryWindow.MarkEntered());
        Assert.Equal(MiniPlayerExitOutcome.RestoreToOwner, mainWindow.DecideExit(MiniPlayerExitReason.RestoreRequested));
        Assert.True(mainWindow.CanEnter);
        Assert.True(secondaryWindow.IsMiniPlayerActive);

        // Closing the main window never affects the independent secondary window's mini player.
        mainWindow.MarkOwnerClosed();
        Assert.False(mainWindow.CanEnter);
        Assert.True(secondaryWindow.IsMiniPlayerActive);
        Assert.Equal(MiniPlayerExitOutcome.RestoreToOwner, secondaryWindow.DecideExit(MiniPlayerExitReason.RestoreRequested));
    }

    // ================= SETTINGS =================

    [Fact]
    public async Task MiniPlayerAlwaysOnTop_IsOnByDefault()
    {
        var settings = new ThemeSettings();
        Assert.True(settings.MiniPlayerAlwaysOnTop);

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();
        Assert.True(loaded.MiniPlayerAlwaysOnTop);
    }

    [Fact]
    public async Task MiniPlayerAlwaysOnTop_PersistsInTheExistingThemeSettingsFile()
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.LoadSettingsAsync();

        using (var settingsVm = CreateSettingsViewModel(service))
        {
            Assert.True(settingsVm.MiniPlayerAlwaysOnTop);

            await settingsVm.SetMiniPlayerAlwaysOnTopAsync(false);
            Assert.False(settingsVm.MiniPlayerAlwaysOnTop);
        }

        var restarted = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var reloaded = await restarted.LoadSettingsAsync();
        Assert.False(reloaded.MiniPlayerAlwaysOnTop);

        // Reuses the one existing settings file rather than adding another.
        var configFiles = Directory.GetFiles(_storagePathService.ConfigDirectory, "*.json");
        Assert.Single(configFiles);
        Assert.Equal("theme_settings.json", Path.GetFileName(configFiles[0]));
    }

    [Fact]
    public async Task MiniPlayerAlwaysOnTop_LeavesTheOtherPlayerPreferencesUntouched()
    {
        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        await service.LoadSettingsAsync();
        await service.UpdatePlayerHudStyleAsync(PlayerHudStyle.Classic);
        await service.UpdatePlayerHudAppearanceAsync(PlayerHudAppearance.Transparent);
        await service.UpdatePlayerHudSizeAsync(110);

        await service.UpdateMiniPlayerAlwaysOnTopAsync(false);

        var reloaded = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var restored = await reloaded.LoadSettingsAsync();

        Assert.False(restored.MiniPlayerAlwaysOnTop);
        Assert.Equal(PlayerHudStyle.Classic, restored.PlayerHudStyle);
        Assert.Equal(PlayerHudAppearance.Transparent, restored.PlayerHudAppearance);
        Assert.Equal(110, restored.PlayerHudSizePercent);
    }

    [Fact]
    public async Task LegacySettingsFileWithoutTheMiniPlayerPreference_DefaultsToOn()
    {
        _storagePathService.EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(
            Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json"),
            "{\"PlayerHudStyle\":\"Classic\",\"PlayerHudSizePercent\":100}");

        var service = new ThemeSettingsService(_storagePathService, NullLogger<ThemeSettingsService>.Instance);
        var loaded = await service.LoadSettingsAsync();

        Assert.True(loaded.MiniPlayerAlwaysOnTop);
        Assert.Equal(PlayerHudStyle.Classic, loaded.PlayerHudStyle);
        Assert.Equal(100, loaded.PlayerHudSizePercent);
    }

    private SettingsViewModel CreateSettingsViewModel(IThemeSettingsService themeSettingsService)
    {
        var themeManager = new ThemeManagerService(
            themeSettingsService,
            paletteApplier: null,
            logger: NullLogger<ThemeManagerService>.Instance);

        return new SettingsViewModel(
            new MiniPlayerStubLibraryManagerService(),
            themeManager: themeManager,
            autoSyncService: null,
            updateService: null,
            updateLifecycle: null,
            dispatcher: null,
            logger: NullLogger<SettingsViewModel>.Instance,
            themeSettingsService: themeSettingsService);
    }

    private sealed class MiniPlayerStubLibraryManagerService : IMLibraryManagerService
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