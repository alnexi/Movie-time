using System;
using System.Collections.Generic;
using MovieTime.App.Common;

namespace MovieTime.Tests;

public sealed class PlaybackCursorCoordinatorTests
{
    [Fact]
    public void Hide_TransfersOwnershipWithoutRestoringCursorBetweenWindows()
    {
        var cursor = new FakeCursor(new IntPtr(1));
        var coordinator = CreateCoordinator(cursor);
        var mainWindow = new object();
        var secondaryWindow = new object();

        coordinator.Hide(mainWindow);
        coordinator.Hide(secondaryWindow);
        coordinator.Restore(mainWindow);

        Assert.Equal(IntPtr.Zero, cursor.Current);
        Assert.Equal(new[] { IntPtr.Zero }, cursor.SetCalls);

        coordinator.Restore(secondaryWindow);

        Assert.Equal(new IntPtr(1), cursor.Current);
        Assert.Equal(new[] { IntPtr.Zero, new IntPtr(1) }, cursor.SetCalls);
    }

    [Fact]
    public void ReassertHidden_AppliesAfterFrameworkResetAndFollowsTransferredOwner()
    {
        var cursor = new FakeCursor(new IntPtr(1));
        var coordinator = CreateCoordinator(cursor);
        var mainWindow = new object();
        var secondaryWindow = new object();
        var frameworkArrow = new IntPtr(3);

        coordinator.Hide(mainWindow);
        cursor.ResetTo(frameworkArrow);

        Assert.True(coordinator.ReassertHidden(mainWindow));
        Assert.Equal(IntPtr.Zero, cursor.Current);

        cursor.ResetTo(frameworkArrow);
        coordinator.Hide(secondaryWindow);

        Assert.False(coordinator.ReassertHidden(mainWindow));
        Assert.Equal(frameworkArrow, cursor.Current);
        Assert.True(coordinator.ReassertHidden(secondaryWindow));
        Assert.Equal(IntPtr.Zero, cursor.Current);

        coordinator.Restore(mainWindow);
        coordinator.Restore(secondaryWindow);

        Assert.Equal(new IntPtr(1), cursor.Current);
        Assert.Equal(new[] { IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, new IntPtr(1) }, cursor.SetCalls);
    }

    [Fact]
    public void Restore_IsSafeWhenOwnerReleasesMoreThanOnce()
    {
        var cursor = new FakeCursor(new IntPtr(1));
        var coordinator = CreateCoordinator(cursor);
        var playbackWindow = new object();

        coordinator.Hide(playbackWindow);
        coordinator.Restore(playbackWindow);
        coordinator.Restore(playbackWindow);

        Assert.Equal(new IntPtr(1), cursor.Current);
        Assert.Equal(new[] { IntPtr.Zero, new IntPtr(1) }, cursor.SetCalls);
    }

    [Fact]
    public void ReleasingAllWindows_RestoresCursorWhenLastOwnerReleases()
    {
        var cursor = new FakeCursor(new IntPtr(1));
        var coordinator = CreateCoordinator(cursor);
        var windows = new[] { new object(), new object(), new object() };

        foreach (var window in windows)
        {
            coordinator.Hide(window);
        }

        coordinator.Restore(windows[0]);
        coordinator.Restore(windows[1]);
        Assert.Equal(IntPtr.Zero, cursor.Current);

        coordinator.Restore(windows[2]);

        Assert.Equal(new IntPtr(1), cursor.Current);
        Assert.Equal(new[] { IntPtr.Zero, new IntPtr(1) }, cursor.SetCalls);
    }

    private static PlaybackCursorCoordinator<object> CreateCoordinator(FakeCursor cursor)
    {
        return new PlaybackCursorCoordinator<object>(cursor.Set, cursor.LoadFallback);
    }

    private sealed class FakeCursor(IntPtr initialCursor)
    {
        public IntPtr Current { get; private set; } = initialCursor;
        public List<IntPtr> SetCalls { get; } = new();

        public IntPtr Set(IntPtr cursor)
        {
            SetCalls.Add(cursor);
            IntPtr previousCursor = Current;
            Current = cursor;
            return previousCursor;
        }

        public void ResetTo(IntPtr cursor) => Current = cursor;

        public IntPtr LoadFallback() => new(2);
    }
}
