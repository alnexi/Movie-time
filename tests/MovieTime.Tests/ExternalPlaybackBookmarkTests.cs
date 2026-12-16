using System;
using System.IO;
using MovieTime.App.Common;
using MovieTime.Core.Playback;
using Xunit;

namespace MovieTime.Tests;

public sealed class ExternalPlaybackBookmarkTests
{
    [Theory]
    [InlineData(PlayerState.Playing)]
    [InlineData(PlayerState.Paused)]
    [InlineData(PlayerState.Buffering)]
    public void TryCreate_AcceptsMidwaySeekableExternalPlayback(PlayerState state)
    {
        var bookmark = ExternalPlaybackBookmark.TryCreate(
            @"C:\Videos\Clip.mkv", false, "Clip", 60_000, 600_000, true, 0, state);

        Assert.NotNull(bookmark);
        Assert.Equal(@"C:\Videos\Clip.mkv", bookmark!.Source);
        Assert.Equal("Clip", bookmark.Title);
        Assert.Equal(60_000, bookmark.PositionMs);
        Assert.False(bookmark.IsOnline);
    }

    [Fact]
    public void TryCreate_RejectsLibraryMedia()
    {
        var bookmark = ExternalPlaybackBookmark.TryCreate(
            @"C:\Videos\Clip.mkv", false, "Clip", 60_000, 600_000, true, libraryMediaId: 12, PlayerState.Playing);

        Assert.Null(bookmark);
    }

    [Theory]
    [InlineData(PlayerState.Opening)]
    [InlineData(PlayerState.Stopped)]
    [InlineData(PlayerState.Ended)]
    [InlineData(PlayerState.Error)]
    [InlineData(PlayerState.Idle)]
    public void TryCreate_RejectsInactivePlayback(PlayerState state)
    {
        var bookmark = ExternalPlaybackBookmark.TryCreate(
            @"C:\Videos\Clip.mkv", false, "Clip", 60_000, 600_000, true, 0, state);

        Assert.Null(bookmark);
    }

    [Fact]
    public void TryCreate_RejectsUnseekableLiveStreamsAndNearFinishedOrStartingPositions()
    {
        Assert.Null(ExternalPlaybackBookmark.TryCreate("https://example.test/live", true, "Live", 60_000, 0, false, 0, PlayerState.Playing));
        Assert.Null(ExternalPlaybackBookmark.TryCreate("https://example.test/live", true, "Live", 60_000, 600_000, false, 0, PlayerState.Playing));
        Assert.Null(ExternalPlaybackBookmark.TryCreate(@"C:\Videos\Clip.mkv", false, "Clip", 500, 600_000, true, 0, PlayerState.Playing));
        Assert.Null(ExternalPlaybackBookmark.TryCreate(@"C:\Videos\Clip.mkv", false, "Clip", 598_000, 600_000, true, 0, PlayerState.Playing));
        Assert.Null(ExternalPlaybackBookmark.TryCreate(@"C:\Videos\Clip.mkv", false, "Clip", 595_000, 600_000, true, 0, PlayerState.Playing));
        Assert.Null(ExternalPlaybackBookmark.TryCreate("", false, "Clip", 60_000, 600_000, true, 0, PlayerState.Playing));
    }

    [Fact]
    public void Store_OfferingTheSameSourceReplacesItsPositionWithoutDuplicates()
    {
        var store = new ExternalPlaybackBookmarkStore();
        int changes = 0;
        store.Changed += () => changes++;

        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Clip.mkv", false, "Clip", 30_000));
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Clip.mkv", false, "Clip", 45_000));

        Assert.Equal(45_000, store.Current!.PositionMs);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Store_MatchesLocalPathsCaseInsensitivelyAndOnlineUrlsCaseSensitively()
    {
        var store = new ExternalPlaybackBookmarkStore();
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Clip.mkv", false, "Clip", 30_000));

        Assert.True(store.MatchesCurrent(@"c:\videos\clip.MKV", false));
        Assert.False(store.MatchesCurrent(@"C:\Videos\Other.mkv", false));

        store.Offer(new ExternalPlaybackBookmark("https://example.test/watch?token=AbC", true, "Online", 30_000));
        Assert.True(store.MatchesCurrent("https://example.test/watch?token=AbC", true));
        Assert.False(store.MatchesCurrent("https://example.test/watch?token=abc", true));
        Assert.False(store.MatchesCurrent("https://example.test/watch?token=AbC", false));
    }

    [Fact]
    public void Store_RemoveClearsOnlyTheMatchingSource()
    {
        var store = new ExternalPlaybackBookmarkStore();
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Clip.mkv", false, "Clip", 30_000));

        store.Remove(@"C:\Videos\Other.mkv", false);
        Assert.NotNull(store.Current);

        store.Remove(@"C:\Videos\Clip.mkv", false);
        Assert.Null(store.Current);
    }

    [Fact]
    public void Store_KeepsLatestExternalVideoAcrossSeparateWindows()
    {
        var store = new ExternalPlaybackBookmarkStore();
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\First.mkv", false, "First", 20_000));
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Second.mkv", false, "Second", 40_000));

        Assert.Equal("Second", store.Current!.Title);
        Assert.Equal(40_000, store.Current.PositionMs);
    }

    [Fact]
    public void Store_ClearRemovesThePendingBookmark()
    {
        var store = new ExternalPlaybackBookmarkStore();
        store.Offer(new ExternalPlaybackBookmark(@"C:\Videos\Clip.mkv", false, "Clip", 30_000));

        store.Clear();

        Assert.Null(store.Current);
    }
}
