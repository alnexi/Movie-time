using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MovieTime.Core.Extensions;
using MovieTime.Core.Streaming;

namespace MovieTime.Tests;

public sealed class OnlineStreamingTests
{
    [Theory]
    [InlineData("https://cdn.example/video.mp4?token=abc", true)]
    [InlineData("http://cdn.example/live.m3u8", true)]
    [InlineData("https://cdn.example/manifest.mpd?session=1", true)]
    [InlineData("https://cdn.example/video.MKV", true)]
    [InlineData("https://www.youtube.com/watch?v=abc", false)]
    [InlineData("https://cdn.example/play", false)]
    [InlineData("https://cdn.example/video.mp3", false)]
    public void IsDirectMediaUri_RecognizesVideoFileAndManifestExtensions(string value, bool expected)
    {
        Assert.Equal(expected, OnlineMediaService.IsDirectMediaUri(new Uri(value)));
    }

    [Theory]
    [InlineData("mp4", true)]
    [InlineData(".MKV", true)]
    [InlineData(".mp3", false)]
    [InlineData("", false)]
    public void IsSupportedVideoExtension_OnlyAcceptsRealContainers(string extension, bool expected)
    {
        Assert.Equal(expected, OnlineMediaService.IsSupportedVideoExtension(extension));
    }

    [Fact]
    public void ParseSingleVideoJson_KeepsOnlyLibVlcSupportedSafeHeaders()
    {
        var source = OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://www.youtube.com/watch?v=abc"),
            """{"url":"https://cdn.example/video.mp4?sig=abc","title":"Example video","ext":"mp4","http_headers":{"User-Agent":"River test","Referer":"https://www.youtube.com/","Cookie":"secret=ignored","Authorization":"Bearer ignored"}}""");

        Assert.Equal("Example video", source.Title);
        Assert.Equal("mp4", source.Format);
        Assert.Equal("https://cdn.example/video.mp4?sig=abc", source.PlaybackUrl);
        Assert.False(source.IsDirectSource);
        Assert.Equal(OnlinePlaybackStrategy.ExtractedNative, source.Strategy);
        Assert.Equal(OnlineMediaKind.Progressive, source.Kind);
        Assert.Equal(OnlineDownloadCapability.ExtractedMedia, source.DownloadCapability);
        Assert.True(source.CanDownload);
        Assert.Equal(2, source.HttpHeaders.Count);
        Assert.Equal("River test", source.HttpHeaders["User-Agent"]);
        Assert.Equal("https://www.youtube.com/", source.HttpHeaders["Referer"]);
        Assert.DoesNotContain("Cookie", source.HttpHeaders.Keys);
        Assert.DoesNotContain("Authorization", source.HttpHeaders.Keys);
    }

    [Fact]
    public void ParseSingleVideoJson_DropsForeignReferrersAndRejectsHttpDowngrades()
    {
        var source = OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://www.youtube.com/watch?v=abc"),
            """{"url":"https://cdn.example/video.mp4","http_headers":{"Referer":"https://tracker.example/?id=1"}}""");
        Assert.Empty(source.HttpHeaders);

        var exception = Assert.Throws<OnlineStreamException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://www.youtube.com/watch?v=abc"),
            """{"url":"http://cdn.example/video.mp4"}"""));
        Assert.Equal(OnlineStreamError.RestrictedAddress, exception.Code);
    }

    [Fact]
    public void ParseSingleVideoJson_RejectsPlaylistsDrmAndNonPublicPlaybackUrls()
    {
        Assert.Throws<InvalidDataException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/list"),
            """{"_type":"playlist","url":"https://cdn.example/video.mp4"}"""));

        var drm = Assert.Throws<OnlineStreamException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/video"),
            """{"url":"https://cdn.example/video.mp4","has_drm":true}"""));
        Assert.Equal(OnlineStreamError.Protected, drm.Code);

        Assert.Throws<ArgumentException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/video"),
            """{"url":"file:///c:/private/video.mp4"}"""));
    }

    [Fact]
    public void ParseSingleVideoJson_RejectsUnknownTransportProtocols()
    {
        var exception = Assert.Throws<OnlineStreamException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/video"),
            """{"url":"https://cdn.example/video.mp4","protocol":"rtmp"}"""));
        Assert.Equal(OnlineStreamError.Unsupported, exception.Code);
    }

    [Fact]
    public void ParseSingleVideoJson_ReportsQualityAndLiveMetadata()
    {
        var source = OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://www.youtube.com/watch?v=abc"),
            """{"url":"https://cdn.example/live.m3u8","protocol":"m3u8_native","is_live":true,"height":720,"formats":[{"height":1080},{"height":720},{"height":360}]}""");

        Assert.Equal(OnlineMediaKind.Hls, source.Kind);
        Assert.True(source.IsLive);
        Assert.Equal(720, source.SelectedHeight);
        Assert.Equal(new[] { "1080p", "720p", "360p" }, source.Qualities.Select(q => q.Label));
    }

    [Fact]
    public void OnlineMediaSource_DoesNotPrintSignedPlaybackUrls()
    {
        var source = OnlineMediaSource.Direct(new Uri("https://cdn.example/movie.mp4?sig=secret-token"));
        Assert.DoesNotContain("secret-token", source.ToString());
        Assert.DoesNotContain("movie.mp4", source.ToString());
    }

    [Theory]
    [InlineData(" 99.8% of 1.2GiB", 99.8)]
    [InlineData("100%", 100)]
    [InlineData("-1%", 1)]
    public void ParseProgressPercent_ParsesExtractorOutput(string line, double expected)
    {
        Assert.Equal(expected, OnlineMediaService.ParseProgressPercent(line));
    }

    [Fact]
    public async Task DownloadManager_DoesNotOverwriteExistingFileWithoutConfirmation()
    {
        using var fixture = new DownloadFixture();
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        await File.WriteAllTextAsync(destination, "keep me");

        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source, destination, replaceExistingConfirmed: false));

        Assert.Equal("keep me", await File.ReadAllTextAsync(destination));
        Assert.Equal(0, fixture.MediaService.DownloadCalls);
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_StagesAndCommitsOnlyCompletedDownload()
    {
        using var fixture = new DownloadFixture();
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        var progress = new List<OnlineMediaDownloadProgress>();

        await fixture.Manager.DownloadToAsync(fixture.Source, destination, replaceExistingConfirmed: false,
            new InlineProgress<OnlineMediaDownloadProgress>(progress.Add));

        Assert.Equal("completed media", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
        Assert.Contains(progress, item => item.Status?.StartsWith("Download saved as ", StringComparison.Ordinal) == true);
        Assert.Equal(1, fixture.MediaService.DownloadCalls);
    }

    [Fact]
    public async Task DownloadManager_UsesCompletedContainerExtensionForDestination()
    {
        using var fixture = new DownloadFixture(completedExtension: ".webm");
        var savedPath = await fixture.Manager.DownloadToAsync(
            fixture.Source, Path.Combine(fixture.DirectoryPath, "movie.mp4"), replaceExistingConfirmed: false);

        Assert.Equal(Path.Combine(fixture.DirectoryPath, "movie.webm"), savedPath);
        Assert.Equal("completed media", await File.ReadAllTextAsync(savedPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_RejectsUnsupportedOutputExtensionsAndCleansStaging()
    {
        using var fixture = new DownloadFixture(completedExtension: ".exe");

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source, Path.Combine(fixture.DirectoryPath, "movie.mp4"), replaceExistingConfirmed: false));

        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_CancellationRemovesPartialStagingAndKeepsDestination()
    {
        using var fixture = new DownloadFixture(cancelDuringDownload: true);
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        await File.WriteAllTextAsync(destination, "keep me");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source, destination, replaceExistingConfirmed: true, cancellationToken: fixture.Cancellation.Token));

        Assert.Equal("keep me", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public void CoreRegistration_ProvidesSeparateDiscoveryAndDownloadServices()
    {
        var root = Path.Combine(Path.GetTempPath(), "RiverOnlineDi_" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            services.AddMovieTimeCore(customStorageRoot: root);
            using var provider = services.BuildServiceProvider();
            Assert.IsType<OnlineMediaDownloadManager>(provider.GetRequiredService<IOnlineMediaDownloadManager>());
            Assert.IsType<OnlineMediaService>(provider.GetRequiredService<IOnlineMediaService>());
            Assert.NotEmpty(provider.GetServices<IOnlineSourceProvider>());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class DownloadFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "RiverOnlineDownload_" + Guid.NewGuid().ToString("N"));
        public FakeOnlineMediaService MediaService { get; }
        public OnlineMediaDownloadManager Manager { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public OnlineMediaSource Source { get; } = OnlineMediaSource.Direct(new Uri("https://cdn.example/movie.mp4"));

        public DownloadFixture(bool cancelDuringDownload = false, string completedExtension = ".mp4")
        {
            Directory.CreateDirectory(DirectoryPath);
            MediaService = new FakeOnlineMediaService(cancelDuringDownload ? Cancellation : null, completedExtension);
            Manager = new OnlineMediaDownloadManager(MediaService);
        }

        public void Dispose()
        {
            Cancellation.Dispose();
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class FakeOnlineMediaService : IOnlineMediaService
    {
        private readonly CancellationTokenSource? _cancelDuringDownload;
        private readonly string _completedExtension;
        public int DownloadCalls { get; private set; }

        public FakeOnlineMediaService(CancellationTokenSource? cancelDuringDownload, string completedExtension)
        {
            _cancelDuringDownload = cancelDuringDownload;
            _completedExtension = completedExtension;
        }

        public Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default) =>
            Task.FromResult(OnlineMediaSource.Direct(sourceUri));

        public async Task<string> DownloadAsync(OnlineMediaSource source, string stagingDirectory,
            IProgress<OnlineMediaDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            var partialPath = Path.Combine(stagingDirectory, "media" + _completedExtension + ".part");
            await File.WriteAllTextAsync(partialPath, "partial", cancellationToken);
            if (_cancelDuringDownload != null)
            {
                _cancelDuringDownload.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            var completedPath = Path.Combine(stagingDirectory, "media" + _completedExtension);
            await File.WriteAllTextAsync(completedPath, "completed media", cancellationToken);
            File.Delete(partialPath);
            return completedPath;
        }
    }
}
