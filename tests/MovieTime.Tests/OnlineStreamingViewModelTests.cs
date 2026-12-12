using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MovieTime.App.ViewModels;
using MovieTime.Core.Streaming;

namespace MovieTime.Tests;

public sealed class OnlineStreamingViewModelTests
{
    [Theory]
    [InlineData("file:///C:/video.mp4")]
    [InlineData("https://user:password@example.com/video.mp4")]
    [InlineData("not a url")]
    public async Task ResolveAndPlayAsync_RejectsInvalidOrCredentialBearingLinks(string link)
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = link;

        await viewModel.ResolveAndPlayAsync();

        Assert.Equal(0, media.ResolveCalls);
        Assert.Null(viewModel.CurrentSource);
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public void PlayDirect_StreamsExtensionlessUrlWithoutWebsiteResolution()
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = "https://cdn.example/live/channel";
        OnlineMediaSource? playedSource = null;
        viewModel.PlaybackRequested += source => playedSource = source;

        Assert.True(viewModel.PlayDirectCommand.CanExecute(null));
        viewModel.PlayDirectCommand.Execute(null);

        Assert.Equal(0, media.ResolveCalls);
        Assert.NotNull(playedSource);
        Assert.True(playedSource.IsDirectSource);
        Assert.Equal("https://cdn.example/live/channel", playedSource.PlaybackUrl);
        Assert.Same(playedSource, viewModel.CurrentSource);
    }

    [Fact]
    public async Task ResolveAndPlayAsync_ResolvesOnlyAfterExplicitPlayAction()
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = "https://www.youtube.com/watch?v=example";
        OnlineMediaSource? playedSource = null;
        viewModel.PlaybackRequested += source => playedSource = source;

        Assert.Equal(0, media.ResolveCalls);
        await viewModel.ResolveAndPlayAsync();

        Assert.Equal(1, media.ResolveCalls);
        Assert.NotNull(playedSource);
        Assert.Same(media.ResolvedSource, viewModel.CurrentSource);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task DownloadAsync_RequiresSelectedDestinationAndOnlyThenStartsDownload()
    {
        var media = new FakeMediaService();
        var downloads = new FakeDownloadManager();
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-output.mp4") };
        using var viewModel = CreateViewModel(media, downloads, dialogs);
        viewModel.Url = "https://cdn.example/movie.mp4";
        await viewModel.ResolveAndPlayAsync();

        Assert.Equal(0, downloads.DownloadCalls);
        await viewModel.DownloadAsync();

        Assert.Equal(1, downloads.DownloadCalls);
        Assert.Equal(dialogs.DestinationPath, downloads.DestinationPath);
        Assert.False(downloads.ReplaceExistingConfirmed);
        Assert.Equal(1, dialogs.PickerCalls);
    }

    [Fact]
    public async Task DownloadAsync_SuggestsVideoFileExtensionForManifestSources()
    {
        var media = new FakeMediaService
        {
            ResolvedSource = OnlineMediaSource.Direct(new Uri("https://cdn.example/live/index.m3u8"))
        };
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-manifest.mp4") };
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), dialogs);
        viewModel.Url = "https://cdn.example/live/index.m3u8";
        await viewModel.ResolveAndPlayAsync();
        await viewModel.DownloadAsync();

        Assert.Equal(".mp4", dialogs.SuggestedExtension);
        Assert.EndsWith(".mp4", dialogs.SuggestedFileName);
    }

    [Fact]
    public async Task DownloadAsync_LeavesExistingDestinationUntouchedWhenReplacementIsDeclined()
    {
        var destination = Path.Combine(Path.GetTempPath(), "river-existing-" + Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllTextAsync(destination, "existing data");
        try
        {
            var downloads = new FakeDownloadManager();
            var dialogs = new FakeDialogs { DestinationPath = destination, ConfirmReplacement = false };
            using var viewModel = CreateViewModel(new FakeMediaService(), downloads, dialogs);
            viewModel.Url = "https://cdn.example/movie.mp4";
            await viewModel.ResolveAndPlayAsync();

            await viewModel.DownloadAsync();

            Assert.Equal(0, downloads.DownloadCalls);
            Assert.Equal("existing data", await File.ReadAllTextAsync(destination));
            Assert.Equal(1, dialogs.ConfirmationCalls);
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Fact]
    public async Task DownloadAsync_PassesExplicitReplacementApprovalToDownloadManager()
    {
        var destination = Path.Combine(Path.GetTempPath(), "river-existing-" + Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllTextAsync(destination, "existing data");
        try
        {
            var downloads = new FakeDownloadManager();
            var dialogs = new FakeDialogs { DestinationPath = destination, ConfirmReplacement = true };
            using var viewModel = CreateViewModel(new FakeMediaService(), downloads, dialogs);
            viewModel.Url = "https://cdn.example/movie.mp4";
            await viewModel.ResolveAndPlayAsync();

            await viewModel.DownloadAsync();

            Assert.Equal(1, downloads.DownloadCalls);
            Assert.True(downloads.ReplaceExistingConfirmed);
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Fact]
    public async Task DownloadAsync_CanBeCanceledAndReportsPartialCleanup()
    {
        var downloads = new FakeDownloadManager { WaitForCancellation = true };
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-canceled.mp4") };
        using var viewModel = CreateViewModel(new FakeMediaService(), downloads, dialogs);
        viewModel.Url = "https://cdn.example/movie.mp4";
        await viewModel.ResolveAndPlayAsync();

        var downloadTask = viewModel.DownloadAsync();
        await downloads.DownloadStarted.Task;
        Assert.True(viewModel.IsCancelVisible);
        viewModel.CancelDownload();
        await downloadTask;

        Assert.Contains("Partial media was removed", viewModel.Status);
        Assert.False(viewModel.IsCancelVisible);
    }

    [Theory]
    [InlineData("http://example.com/movie.mp4", true)]
    [InlineData("https://example.com/page", true)]
    [InlineData("file:///movie.mp4", false)]
    [InlineData("https://user:pass@example.com/movie.mp4", false)]
    public void TryParseSourceUri_OnlyAcceptsCredentialFreeHttpAndHttps(string input, bool expected)
    {
        Assert.Equal(expected, OnlineStreamingViewModel.TryParseSourceUri(input, out _));
    }

    private static OnlineStreamingViewModel CreateViewModel(
        FakeMediaService media,
        FakeDownloadManager downloads,
        FakeDialogs dialogs) => new(media, downloads, dialogs);

    private sealed class FakeMediaService : IOnlineMediaService
    {
        public int ResolveCalls { get; private set; }
        public OnlineMediaSource ResolvedSource { get; init; } = OnlineMediaSource.Direct(new Uri("https://cdn.example/video.mp4"));

        public Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default)
        {
            ResolveCalls++;
            return Task.FromResult(ResolvedSource);
        }

        public Task<string> DownloadAsync(
            OnlineMediaSource source,
            string stagingDirectory,
            IProgress<OnlineMediaDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDownloadManager : IOnlineMediaDownloadManager
    {
        public int DownloadCalls { get; private set; }
        public string? DestinationPath { get; private set; }
        public bool ReplaceExistingConfirmed { get; private set; }
        public bool WaitForCancellation { get; init; }
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> DownloadToAsync(
            OnlineMediaSource source,
            string destinationPath,
            bool replaceExistingConfirmed,
            IProgress<OnlineMediaDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default,
            Func<string, Task<bool>>? confirmReplacementAsync = null)
        {
            DownloadCalls++;
            DestinationPath = destinationPath;
            ReplaceExistingConfirmed = replaceExistingConfirmed;
            DownloadStarted.TrySetResult();
            if (WaitForCancellation)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            progress?.Report(new OnlineMediaDownloadProgress(100, "Download saved"));
            return destinationPath;
        }
    }

    private sealed class FakeDialogs : IOnlineStreamingDialogService
    {
        public string? DestinationPath { get; init; }
        public bool ConfirmReplacement { get; init; }
        public string? SuggestedFileName { get; private set; }
        public string? SuggestedExtension { get; private set; }
        public int PickerCalls { get; private set; }
        public int ConfirmationCalls { get; private set; }

        public Task<string?> PickDownloadDestinationAsync(string suggestedFileName, string extension)
        {
            PickerCalls++;
            SuggestedFileName = suggestedFileName;
            SuggestedExtension = extension;
            return Task.FromResult(DestinationPath);
        }

        public Task<bool> ConfirmReplaceAsync(string destinationPath)
        {
            ConfirmationCalls++;
            return Task.FromResult(ConfirmReplacement);
        }
    }
}
