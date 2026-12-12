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
    [InlineData("https://www.youtube.com/watch?v=abc", false)]
    [InlineData("https://cdn.example/play", false)]
    public void IsDirectMediaUri_RecognizesVideoFileAndManifestExtensions(string value, bool expected)
    {
        Assert.Equal(expected, OnlineMediaService.IsDirectMediaUri(new Uri(value)));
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
        Assert.Equal(2, source.HttpHeaders.Count);
        Assert.Equal("River test", source.HttpHeaders["User-Agent"]);
        Assert.Equal("https://www.youtube.com/", source.HttpHeaders["Referer"]);
        Assert.DoesNotContain("Cookie", source.HttpHeaders.Keys);
        Assert.DoesNotContain("Authorization", source.HttpHeaders.Keys);
    }

    [Fact]
    public void ParseSingleVideoJson_RejectsPlaylistsAndNonHttpPlaybackUrls()
    {
        Assert.Throws<InvalidDataException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/list"),
            """{"_type":"playlist","url":"https://cdn.example/video.mp4"}"""));

        Assert.Throws<ArgumentException>(() => OnlineMediaService.ParseSingleVideoJson(
            new Uri("https://example.com/video"),
            """{"url":"file:///c:/private/video.mp4"}"""));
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

        await fixture.Manager.DownloadToAsync(
            fixture.Source,
            destination,
            replaceExistingConfirmed: false,
            new InlineProgress<OnlineMediaDownloadProgress>(progress.Add));

        Assert.Equal("completed media", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
        Assert.Contains(progress, item => item.Status?.StartsWith("Download saved as ", StringComparison.Ordinal) == true);
        Assert.Equal(1, fixture.MediaService.DownloadCalls);
    }

    [Fact]
    public async Task DownloadManager_ReplacesDestinationOnlyAfterExplicitConfirmation()
    {
        using var fixture = new DownloadFixture();
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        await File.WriteAllTextAsync(destination, "old media");

        await fixture.Manager.DownloadToAsync(fixture.Source, destination, replaceExistingConfirmed: true);

        Assert.Equal("completed media", await File.ReadAllTextAsync(destination));
    }

    [Fact]
    public async Task DownloadManager_UsesCompletedContainerExtensionForDestination()
    {
        using var fixture = new DownloadFixture(completedExtension: ".webm");
        var selectedPath = Path.Combine(fixture.DirectoryPath, "movie.mp4");

        var savedPath = await fixture.Manager.DownloadToAsync(
            fixture.Source,
            selectedPath,
            replaceExistingConfirmed: false);

        Assert.Equal(Path.Combine(fixture.DirectoryPath, "movie.webm"), savedPath);
        Assert.False(File.Exists(selectedPath));
        Assert.Equal("completed media", await File.ReadAllTextAsync(savedPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_RejectsUnsupportedOutputExtensionsAndCleansStaging()
    {
        using var fixture = new DownloadFixture(completedExtension: ".exe");
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source,
            destination,
            replaceExistingConfirmed: false));

        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_AsksBeforeReplacingCompletedContainerDestination()
    {
        using var fixture = new DownloadFixture(completedExtension: ".webm");
        var selectedPath = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        var actualPath = Path.Combine(fixture.DirectoryPath, "movie.webm");
        await File.WriteAllTextAsync(actualPath, "old webm");
        string? confirmationPath = null;

        var savedPath = await fixture.Manager.DownloadToAsync(
            fixture.Source,
            selectedPath,
            replaceExistingConfirmed: false,
            confirmReplacementAsync: path =>
            {
                confirmationPath = path;
                return Task.FromResult(true);
            });

        Assert.Equal(actualPath, confirmationPath);
        Assert.Equal(actualPath, savedPath);
        Assert.Equal("completed media", await File.ReadAllTextAsync(actualPath));
    }

    [Fact]
    public async Task DownloadManager_LeavesCompletedContainerDestinationUntouchedWhenReplacementIsDeclined()
    {
        using var fixture = new DownloadFixture(completedExtension: ".webm");
        var selectedPath = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        var actualPath = Path.Combine(fixture.DirectoryPath, "movie.webm");
        await File.WriteAllTextAsync(actualPath, "old webm");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source,
            selectedPath,
            replaceExistingConfirmed: false,
            confirmReplacementAsync: _ => Task.FromResult(false)));

        Assert.Equal("old webm", await File.ReadAllTextAsync(actualPath));
        Assert.False(File.Exists(selectedPath));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task DownloadManager_CancellationRemovesPartialStagingAndKeepsDestination()
    {
        using var fixture = new DownloadFixture(cancelDuringDownload: true);
        var destination = Path.Combine(fixture.DirectoryPath, "movie.mp4");
        await File.WriteAllTextAsync(destination, "keep me");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.DownloadToAsync(
            fixture.Source,
            destination,
            replaceExistingConfirmed: true,
            cancellationToken: fixture.Cancellation.Token));

        Assert.Equal("keep me", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.EnumerateDirectories(fixture.DirectoryPath));
    }

    [Fact]
    public async Task CoreRegistration_ProvidesDownloadManager()
    {
        var root = Path.Combine(Path.GetTempPath(), "RiverOnlineDi_" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            services.AddMovieTimeCore(customStorageRoot: root);
            using var provider = services.BuildServiceProvider();
            Assert.IsType<OnlineMediaDownloadManager>(provider.GetRequiredService<IOnlineMediaDownloadManager>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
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
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public InlineProgress(Action<T> report) => _report = report;

        public void Report(T value) => _report(value);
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

        public async Task<string> DownloadAsync(
            OnlineMediaSource source,
            string stagingDirectory,
            IProgress<OnlineMediaDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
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
