using MovieTime.App.Common;
using Xunit;

namespace MovieTime.Tests;

public sealed class PlaybackWindowRegistryTests
{
    [Fact]
    public void TryGet_UsesNormalizedCaseInsensitivePath()
    {
        var registry = new PlaybackWindowRegistry<object>();
        var window = new object();
        var path = Path.Combine(Path.GetTempPath(), "River", "Episode One.mkv");

        Assert.True(registry.TryAdd(path, window));
        Assert.True(registry.TryGet(path.ToUpperInvariant(), out var found));
        Assert.Same(window, found);
        Assert.True(PlaybackWindowRegistry<object>.PathsEqual(path, path.ToUpperInvariant()));
    }

    [Fact]
    public void TryAdd_DoesNotReplaceAnAlreadyRegisteredMediaPath()
    {
        var registry = new PlaybackWindowRegistry<object>();
        var firstWindow = new object();
        var duplicateWindow = new object();
        var path = Path.Combine(Path.GetTempPath(), "River", "Movie.mkv");

        Assert.True(registry.TryAdd(path, firstWindow));
        Assert.False(registry.TryAdd(path.ToUpperInvariant(), duplicateWindow));
        Assert.True(registry.TryGet(path, out var found));
        Assert.Same(firstWindow, found);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void TryGet_UsesCaseSensitiveOnlineUrlPathAndQuery()
    {
        var registry = new PlaybackWindowRegistry<object>();
        var firstWindow = new object();
        var differentPathCase = new object();
        var differentQueryCase = new object();

        Assert.True(registry.TryAdd("https://example.test/Video/Stream?token=AbC", firstWindow));
        Assert.True(registry.TryGet("https://EXAMPLE.test/Video/Stream?token=AbC", out var found));
        Assert.Same(firstWindow, found);
        Assert.False(registry.TryGet("https://example.test/video/Stream?token=AbC", out _));
        Assert.False(registry.TryGet("https://example.test/Video/Stream?token=abc", out _));
        Assert.True(registry.TryAdd("https://example.test/video/Stream?token=AbC", differentPathCase));
        Assert.True(registry.TryAdd("https://example.test/Video/Stream?token=abc", differentQueryCase));
        Assert.Equal(3, registry.Count);
    }

    [Fact]
    public void Remove_RequiresTheRegisteredWindowInstance()
    {
        var registry = new PlaybackWindowRegistry<object>();
        var window = new object();
        var otherWindow = new object();
        var path = Path.Combine(Path.GetTempPath(), "River", "Movie.mkv");
        registry.TryAdd(path, window);

        Assert.False(registry.Remove(path, otherWindow));
        Assert.True(registry.Remove(path, window));
        Assert.False(registry.TryGet(path, out _));
        Assert.Equal(0, registry.Count);
    }
}
