using System;
using System.Collections.Generic;
using MovieTime.App.Common;

namespace MovieTime.Tests;

public sealed class PlaybackCursorCoordinatorTests
{
    [Fact]
    public void Hide_TransfersOwnershipWithoutShowingCursorBetweenWindows()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var mainWindow = new object();
        var secondaryWindow = new object();

        coordinator.Hide(mainWindow);
        coordinator.Hide(secondaryWindow);
        coordinator.Restore(mainWindow);

        Assert.False(display.IsVisible);
        Assert.Equal(new[] { false }, display.Requests);

        coordinator.Restore(secondaryWindow);

        Assert.True(display.IsVisible);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void CursorShapeResetWhileHidden_DoesNotRevealCursorOrRequestAnotherHide()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var playbackWindow = new object();

        coordinator.Hide(playbackWindow);
        display.ResetShape(new IntPtr(3)); // Windows or WinUI sets an arrow shape again.
        coordinator.Hide(playbackWindow);  // Repeated hide requests from the same owner are no-ops.

        Assert.False(display.IsVisible);
        Assert.Equal(new IntPtr(3), display.Shape);
        Assert.Equal(new[] { false }, display.Requests);
    }

    [Fact]
    public void Hide_IsIdempotentForRepeatedCallsFromOneWindow()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var playbackWindow = new object();

        coordinator.Hide(playbackWindow);
        coordinator.Hide(playbackWindow);
        coordinator.Hide(playbackWindow);
        coordinator.Restore(playbackWindow);

        Assert.True(display.IsVisible);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void Restore_IsSafeWhenOwnerReleasesMoreThanOnce()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var playbackWindow = new object();

        coordinator.Hide(playbackWindow);
        coordinator.Restore(playbackWindow);
        coordinator.Restore(playbackWindow);

        Assert.True(display.IsVisible);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void ReleasingAllWindows_RevealsCursorOnlyWhenLastOwnerReleases()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var windows = new[] { new object(), new object(), new object() };

        foreach (var window in windows)
        {
            coordinator.Hide(window);
        }

        coordinator.Restore(windows[0]);
        coordinator.Restore(windows[1]);
        Assert.False(display.IsVisible);

        coordinator.Restore(windows[2]);

        Assert.True(display.IsVisible);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void RestoreCurrent_WithoutHiddenOwner_DoesNotTouchCursor()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);

        coordinator.RestoreCurrent();

        Assert.True(display.IsVisible);
        Assert.Empty(display.Requests);
    }

    [Fact]
    public void RepeatedHudHideAndShowCycles_KeepDisplayCounterBalanced()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var playbackWindow = new object();

        for (int cycle = 0; cycle < 3; cycle++)
        {
            coordinator.Hide(playbackWindow);
            Assert.False(display.IsVisible);

            coordinator.RestoreCurrent();
            Assert.True(display.IsVisible);
        }

        Assert.Equal(new[] { false, true, false, true, false, true }, display.Requests);
        Assert.Equal(0, display.DisplayCount);
    }

    [Fact]
    public void NonOwnerWindow_CannotRevealCursorHiddenByAnotherWindow()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var hiddenWindow = new object();
        var otherWindow = new object();

        coordinator.Hide(hiddenWindow);
        coordinator.Restore(otherWindow);

        Assert.False(display.IsVisible);
        Assert.Equal(new[] { false }, display.Requests);

        coordinator.Restore(hiddenWindow);

        Assert.True(display.IsVisible);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void WrappedHudCycle_RestoreCurrentThenOwnerRestore_DoesNotRevealTwice()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var playbackWindow = new object();

        coordinator.Hide(playbackWindow);
        coordinator.RestoreCurrent();
        coordinator.Restore(playbackWindow);

        // A stale owner must not push the display counter above zero.
        Assert.Equal(0, display.DisplayCount);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    [Fact]
    public void ManyHidesFromDifferentWindows_NeverDecrementBelowMinusOne()
    {
        var display = new FakeCursorDisplay();
        var coordinator = CreateCoordinator(display);
        var windows = new[] { new object(), new object(), new object(), new object() };

        foreach (var window in windows)
        {
            coordinator.Hide(window);
        }

        Assert.Equal(-1, display.DisplayCount);
        Assert.Equal(new[] { false }, display.Requests);

        coordinator.Restore(windows[^1]);

        Assert.Equal(0, display.DisplayCount);
        Assert.Equal(new[] { false, true }, display.Requests);
    }

    private static PlaybackCursorCoordinator<object> CreateCoordinator(FakeCursorDisplay display)
    {
        return new PlaybackCursorCoordinator<object>(display.SetVisible);
    }

    /// <summary>
    /// Models the Win32 display counter: ShowCursor(FALSE) decrements it, ShowCursor(TRUE) increments it, and the cursor
    /// is visible while it is 0 or greater. The cursor shape is tracked separately, as SetCursor does.
    /// </summary>
    private sealed class FakeCursorDisplay
    {
        public List<bool> Requests { get; } = new();
        public IntPtr Shape { get; private set; } = new(1);
        public int DisplayCount { get; private set; }
        public bool IsVisible => DisplayCount >= 0;

        public void SetVisible(bool visible)
        {
            Requests.Add(visible);
            DisplayCount += visible ? 1 : -1;
        }

        public void ResetShape(IntPtr shape) => Shape = shape;
    }
}
