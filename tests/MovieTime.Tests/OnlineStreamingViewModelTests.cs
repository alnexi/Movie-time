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
    [InlineData("https://127.0.0.1/video.mp4")]
    [InlineData("https://router.local/video.mp4")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task DiscoverAsync_RejectsInvalidOrNonPublicLinks(string link)
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = link;

        await viewModel.DiscoverAsync();

        Assert.Equal(0, media.ResolveCalls);
        Assert.Null(viewModel.CurrentSource);
        Assert.True(viewModel.HasError);
        Assert.False(viewModel.CanPlay);
        Assert.False(viewModel.CanDownload);
    }

    [Fact]
    public async Task DiscoverAsync_ShowsSourceWithoutStartingPlayback()
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = "https://www.youtube.com/watch?v=example";
        var played = 0;
        viewModel.PlaybackRequested += _ => played++;

        await viewModel.DiscoverAsync();

        Assert.Equal(1, media.ResolveCalls);
        Assert.Equal(0, played);
        Assert.True(viewModel.HasCurrentSource);
        Assert.True(viewModel.CanPlay);
        Assert.Same(media.ResolvedSource, viewModel.CurrentSource);
    }

    [Fact]
    public async Task PlayOnlineCommand_OpensPreviouslyDiscoveredSourceInRiverPlayer()
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = "https://www.youtube.com/watch?v=example";
        OnlineMediaSource? playedSource = null;
        viewModel.PlaybackRequested += source => playedSource = source;
        await viewModel.DiscoverAsync();

        viewModel.PlayOnlineCommand.Execute(null);

        Assert.Equal(1, media.ResolveCalls);
        Assert.Same(media.ResolvedSource, playedSource);
    }

    [Fact]
    public async Task ResolveAndPlayAsync_ReopensDirectSourceWithoutWebsiteResolution()
    {
        var media = new FakeMediaService();
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-direct.mp4") };
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), dialogs);
        viewModel.Url = "https://cdn.example/movie.mp4";
        OnlineMediaSource? playedSource = null;
        viewModel.PlaybackRequested += source => playedSource = source;
        await viewModel.DiscoverAsync();

        await viewModel.ResolveAndPlayAsync();

        Assert.Equal(1, media.ResolveCalls);
        Assert.Same(media.ResolvedSource, playedSource);
        Assert.True(viewModel.CanDownload);
    }

    [Fact]
    public async Task DownloadAsync_RequiresSelectedDestinationAndOnlyThenStartsDownload()
    {
        var media = new FakeMediaService();
        var downloads = new FakeDownloadManager();
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-output.mp4") };
        using var viewModel = CreateViewModel(media, downloads, dialogs);
        viewModel.Url = "https://cdn.example/movie.mp4";
        await viewModel.DiscoverAsync();

        Assert.Equal(0, downloads.DownloadCalls);
        await viewModel.DownloadAsync();

        Assert.Equal(1, downloads.DownloadCalls);
        Assert.Equal(dialogs.DestinationPath, downloads.DestinationPath);
        Assert.False(downloads.ReplaceExistingConfirmed);
        Assert.Equal(1, dialogs.PickerCalls);
        Assert.EndsWith(".mp4", dialogs.SuggestedFileName);
        Assert.Equal(".mp4", dialogs.SuggestedExtension);
    }

    [Fact]
    public async Task DownloadAsync_SuggestsVideoContainerForExtractedAndManifestSources()
    {
        var media = new FakeMediaService
        {
            ResolvedSource = OnlineMediaSource.Direct(new Uri("https://cdn.example/live/index.m3u8"))
        };
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-manifest.mp4") };
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), dialogs);
        viewModel.Url = "https://cdn.example/live/index.m3u8";
        await viewModel.DiscoverAsync();

        Assert.True(viewModel.CanDownload);
        await viewModel.DownloadAsync();

        Assert.Equal(".mp4", dialogs.SuggestedExtension);
        Assert.EndsWith(".mp4", dialogs.SuggestedFileName);
    }

    [Fact]
    public async Task DownloadAsync_SuggestsOriginalContainerForProgressiveSource()
    {
        var media = new FakeMediaService
        {
            ResolvedSource = OnlineMediaSource.Direct(new Uri("https://cdn.example/movie.webm?token=1"))
        };
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-output.webm") };
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), dialogs);
        viewModel.Url = "https://cdn.example/movie.webm?token=1";
        await viewModel.DiscoverAsync();
        await viewModel.DownloadAsync();

        Assert.Equal(".webm", dialogs.SuggestedExtension);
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
            await viewModel.DiscoverAsync();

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
            await viewModel.DiscoverAsync();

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
    public async Task DownloadAsync_CanBeCanceledAndReportsNoPartialSavedMedia()
    {
        var downloads = new FakeDownloadManager { WaitForCancellation = true };
        var dialogs = new FakeDialogs { DestinationPath = Path.Combine(Path.GetTempPath(), "river-canceled.mp4") };
        using var viewModel = CreateViewModel(new FakeMediaService(), downloads, dialogs);
        viewModel.Url = "https://cdn.example/movie.mp4";
        await viewModel.DiscoverAsync();

        var downloadTask = viewModel.DownloadAsync();
        await downloads.DownloadStarted.Task;
        Assert.True(viewModel.IsCancelVisible);
        viewModel.CancelOperation();
        await downloadTask;

        Assert.Contains("No incomplete video was saved", viewModel.Status);
        Assert.False(viewModel.IsCancelVisible);
    }

    [Fact]
    public async Task ChangingUrl_ClearsPreviousSourceAndError()
    {
        var media = new FakeMediaService();
        using var viewModel = CreateViewModel(media, new FakeDownloadManager(), new FakeDialogs());
        viewModel.Url = "https://cdn.example/movie.mp4";
        await viewModel.DiscoverAsync();
        Assert.True(viewModel.HasCurrentSource);

        viewModel.Url = "https://cdn.example/other.mp4";

        Assert.False(viewModel.HasCurrentSource);
        Assert.False(viewModel.HasError);
        Assert.False(viewModel.CanPlay);
    }

    [Theory]
    [InlineData("http://example.com/movie.mp4", true)]
    [InlineData("https://example.com/page", true)]
    [InlineData("file:///movie.mp4", false)]
    [InlineData("https://user:pass@example.com/movie.mp4", false)]
    public void TryParseSourceUri_OnlyAcceptsCredentialFreePublicHttpAndHttps(string input, bool expected)
    {
        Assert.Equal(expected, OnlineStreamingViewModel.TryParseSourceUri(input, out _));
    }

    private static OnlineStreamingViewModel CreateViewModel(
        FakeMediaService media, FakeDownloadManager downloads, FakeDialogs dialogs) => new(media, downloads, dialogs);

    private sealed class FakeMediaService : IOnlineMediaService
    {
        public int ResolveCalls { get; private set; }
        public OnlineMediaSource ResolvedSource { get; init; } = OnlineMediaSource.Direct(new Uri("https://cdn.example/video.mp4"));

        public Task<OnlineMediaSource> ResolveAsync(Uri sourceUri, CancellationToken cancellationToken = default)
        {
            ResolveCalls++;
            return Task.FromResult(ResolvedSource);
        }

        public Task<string> DownloadAsync(OnlineMediaSource source, string stagingDirectory,
            IProgress<OnlineMediaDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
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
        public bool OpenWebsiteResult { get; init; } = true;
        public Uri? OpenedUri { get; private set; }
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

        public Task<bool> OpenWebsiteAsync(Uri uri)
        {
            OpenedUri = uri;
            return Task.FromResult(OpenWebsiteResult);
        }
    }
}
