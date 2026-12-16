using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core.Database;
using MovieTime.Core.Database.Repositories;
using MovieTime.Core.Entities;
using MovieTime.Core.Playback;
using MovieTime.Core.Services;
using MovieTime.Core.Streaming;
using Xunit;

namespace MovieTime.Tests;

public sealed class PlayerViewModelTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly DatabaseService _databaseService;
    private readonly MovieRepository _movieRepository;
    private readonly MediaFileRepository _mediaFileRepository;
    private readonly PlaybackProgressRepository _progressRepository;
    private readonly EpisodeRepository _episodeRepository;
    private readonly SeriesRepository _seriesRepository;
    private readonly SeasonRepository _seasonRepository;
    private readonly FakeVlcPlayerService _fakePlayer;

    public PlayerViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PlayerViewModelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_player.db");

        var storage = new StoragePathService(_tempDir);
        _databaseService = new DatabaseService(storage, NullLogger<DatabaseService>.Instance, _dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _movieRepository = new MovieRepository(_databaseService);
        _mediaFileRepository = new MediaFileRepository(_databaseService);
        _progressRepository = new PlaybackProgressRepository(_databaseService);
        _episodeRepository = new EpisodeRepository(_databaseService);
        _seriesRepository = new SeriesRepository(_databaseService);
        _seasonRepository = new SeasonRepository(_databaseService);
        _fakePlayer = new FakeVlcPlayerService();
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
            // best effort
        }
    }

    private PlayerViewModel CreateViewModel(
        IDispatcherService? dispatcher = null,
        IHudInactivityTimer? hudInactivityTimer = null,
        PlaybackPowerManager? powerManager = null)
    {
        return new PlayerViewModel(
            _fakePlayer,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance,
            dispatcher: dispatcher,
            episodeRepository: _episodeRepository,
            seriesRepository: _seriesRepository,
            seasonRepository: _seasonRepository,
            hudInactivityTimer: hudInactivityTimer,
            powerManager: powerManager);
    }

    [Fact]
    public async Task InitializeAsync_ExternalVideo_OffersBookmarkOnCloseWithItsActualPosition()
    {
        var clipPath = Path.Combine(_tempDir, "External.Clip.mp4");
        File.WriteAllBytes(clipPath, new byte[16]);
        using var vm = CreateViewModel();
        ExternalPlaybackBookmark? created = null;
        bool finished = false;
        vm.ExternalPlaybackBookmarkCreated += bookmark => created = bookmark;
        vm.ExternalPlaybackFinished += (source, online) => finished = true;

        await vm.InitializeAsync(clipPath);
        _fakePlayer.SimulateDurationChanged(600_000);
        _fakePlayer.SimulatePositionChanged(60_000, 0.1f);
        await vm.StopPlaybackAsync();

        Assert.NotNull(created);
        Assert.Equal(clipPath, created!.Source);
        Assert.Equal("External.Clip", created.Title);
        Assert.Equal(60_000, created.PositionMs);
        Assert.False(created.IsOnline);
        Assert.False(finished);
        Assert.Equal(0, vm.MediaFileId);
    }

    [Fact]
    public async Task CreateExternalBookmark_IsNullForRegisteredLibraryMedia()
    {
        var moviePath = Path.Combine(_tempDir, "Library.Movie.2020.mkv");
        File.WriteAllBytes(moviePath, new byte[16]);
        var movie = new Movie { Title = "Library Movie", ReleaseYear = 2020 };
        await _movieRepository.InsertAsync(movie);
        var mediaFile = new MediaFile
        {
            MovieId = movie.Id,
            FilePath = moviePath,
            FileName = "Library.Movie.2020.mkv",
            FileExtension = ".mkv"
        };
        await _mediaFileRepository.InsertAsync(mediaFile);

        using var vm = CreateViewModel();
        await vm.InitializeAsync(moviePath, movie.Id);
        _fakePlayer.SimulateDurationChanged(600_000);
        _fakePlayer.SimulatePositionChanged(60_000, 0.1f);

        Assert.Null(vm.CreateExternalBookmark());
    }

    [Fact]
    public async Task ExternalPlaybackFinished_IsRaisedWhenAnExternalVideoEnds()
    {
        var clipPath = Path.Combine(_tempDir, "External.Ended.mkv");
        File.WriteAllBytes(clipPath, new byte[16]);
        using var vm = CreateViewModel();
        string? finishedSource = null;
        bool? finishedOnline = null;
        vm.ExternalPlaybackFinished += (source, online) => { finishedSource = source; finishedOnline = online; };

        await vm.InitializeAsync(clipPath);
        _fakePlayer.SimulateDurationChanged(120_000);
        _fakePlayer.SimulatePositionChanged(119_000, 0.99f);
        _fakePlayer.SimulateMediaEnded();

        Assert.Equal(clipPath, finishedSource);
        Assert.False(finishedOnline);
    }

    [Fact]
    public async Task PlaybackPowerManager_FollowsThisPlayersPlayingStateAndReleasesOnDispose()
    {
        var request = new FakePowerRequest();
        var powerManager = new PlaybackPowerManager(request);
        var clipPath = Path.Combine(_tempDir, "External.Power.mkv");
        File.WriteAllBytes(clipPath, new byte[16]);
        using var vm = CreateViewModel(powerManager: powerManager);

        await vm.InitializeAsync(clipPath);
        Assert.True(request.IsHeld);

        _fakePlayer.Pause();
        Assert.False(request.IsHeld);

        _fakePlayer.Play();
        Assert.True(request.IsHeld);

        await vm.StopPlaybackAsync();
        Assert.False(request.IsHeld);
    }

    private sealed class FakePowerRequest : IPlaybackPowerRequest
    {
        public int Acquires { get; private set; }
        public int Releases { get; private set; }
        public bool IsHeld => Acquires > Releases;

        public IDisposable? Acquire()
        {
            Acquires++;
            return new Lease(this);
        }

        private sealed class Lease(FakePowerRequest owner) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                owner.Releases++;
            }
        }
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(45000, "00:45")]
    [InlineData(273000, "04:33")]
    [InlineData(3600000, "01:00:00")]
    [InlineData(5045000, "01:24:05")]
    [InlineData(-500, "00:00")]
    public void FormatTime_ProducesCorrectDisplays(long milliseconds, string expected)
    {
        var result = PlayerViewModel.FormatTime(milliseconds);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task InitializeAsync_WithMissingFile_SetsError()
    {
        var vm = CreateViewModel();
        await vm.InitializeAsync(@"C:\NonExistent\film.mkv");

        Assert.True(vm.HasError);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("could not be found", vm.ErrorMessage);
    }

    [Fact]
    public async Task InitializeOnlineAsync_LeavesOnlinePlaybackOutsideLocalLibraryAndProgress()
    {
        var localMedia = new MediaFile
        {
            FilePath = Path.Combine(_tempDir, "local-library-movie.mp4"),
            FileName = "local-library-movie.mp4",
            FileExtension = ".mp4"
        };
        await _mediaFileRepository.InsertAsync(localMedia);
        await _progressRepository.SaveProgressAsync(
            localMedia.Id,
            movieId: null,
            positionTicks: 15_000,
            durationTicks: 120_000,
            isFinished: false);
        var progressBefore = await _progressRepository.GetByMediaFileIdAsync(localMedia.Id);

        using var vm = CreateViewModel();
        var source = OnlineMediaSource.Direct(new Uri("https://cdn.example/live/movie"));
        await vm.InitializeOnlineAsync(source);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(90_000, 0.3f);
        await vm.StopPlaybackAsync();

        var progressAfter = await _progressRepository.GetByMediaFileIdAsync(localMedia.Id);
        Assert.True(vm.IsOnlinePlayback);
        Assert.Equal(0, vm.MediaFileId);
        Assert.Equal(source.PlaybackUrl, vm.FilePath);
        Assert.Equal(source.PlaybackUrl, _fakePlayer.LastOpenedFile);
        Assert.NotNull(progressBefore);
        Assert.NotNull(progressAfter);
        Assert.Equal(progressBefore.PositionTicks, progressAfter.PositionTicks);
        Assert.Equal(progressBefore.DurationTicks, progressAfter.DurationTicks);
        Assert.Equal(progressBefore.PlayCount, progressAfter.PlayCount);
    }

    [Fact]
    public async Task InitializeAsync_WithValidFile_LoadsMovieAndMediaInfo()
    {
        var testFile = Path.Combine(_tempDir, "Inception.2010.mkv");
        File.WriteAllBytes(testFile, new byte[64]);

        var movie = new Movie
        {
            Title = "Inception",
            ReleaseYear = 2010,
            Edition = "Theatrical"
        };
        await _movieRepository.InsertAsync(movie);

        var mediaFile = new MediaFile
        {
            MovieId = movie.Id,
            FilePath = testFile,
            FileName = "Inception.2010.mkv",
            FileExtension = ".mkv",
            VideoWidth = 3840,
            VideoHeight = 2160,
            VideoCodec = "HEVC",
            AudioCodec = "DTS 5.1",
            SizeBytes = 1024L * 1024L * 1024L * 8L,
            ContainerFormat = "mkv"
        };
        await _mediaFileRepository.InsertAsync(mediaFile);

        var vm = CreateViewModel();
        await vm.InitializeAsync(testFile, movie.Id);

        Assert.False(vm.HasError);
        Assert.Equal("Inception", vm.MovieTitle);
        Assert.Equal("2010 • Theatrical • 4K UHD • HEVC", vm.ContextSubtitle);
        Assert.Equal("3840 x 2160", vm.ResolutionDisplay);
        Assert.Equal("HEVC", vm.VideoCodecDisplay);
        Assert.Equal("DTS 5.1", vm.AudioCodecDisplay);
        Assert.Equal("MKV", vm.FormatDisplay);
        Assert.Equal("8.0 GB", vm.FileSizeDisplay);
        Assert.Equal(testFile, _fakePlayer.LastOpenedFile);
    }

    [Fact]
    public async Task NextEpisodeButtonVisibility_UsesInclusiveMediaTimeThresholdAndWorksWhilePaused()
    {
        var sequence = await CreateEpisodeSequenceAsync();
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.Pause();
        _fakePlayer.SimulateDurationChanged(300_000);
        // 180 s before the end is 120 000 ms into a 300 000 ms episode.
        _fakePlayer.SimulatePositionChanged(119_999, 119_999f / 300_000f);

        Assert.False(vm.IsPlaying);
        Assert.False(vm.IsNextEpisodeButtonVisible);

        _fakePlayer.SimulatePositionChanged(120_000, 0.4f);
        Assert.True(vm.IsNextEpisodeButtonVisible);
        vm.IsControlsVisible = false;
        Assert.True(vm.IsNextEpisodeButtonVisible);

        vm.SetPlaybackRate(2.0f);
        Assert.True(vm.IsNextEpisodeButtonVisible);

        // Seeking back before the final three minutes hides it again.
        vm.SeekToRatio(0.3);
        Assert.False(vm.IsNextEpisodeButtonVisible);
        vm.SeekToRatio(0.8);
        Assert.True(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task NextEpisodeButtonVisibility_ShowsImmediatelyForEpisodesShorterThanTheWindow()
    {
        var sequence = await CreateEpisodeSequenceAsync();
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);

        // A 100 s episode is always inside the final three minutes, so the button is available from the start.
        _fakePlayer.SimulateDurationChanged(100_000);
        _fakePlayer.SimulatePositionChanged(0, 0f);

        Assert.True(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task NextEpisodeButtonVisibility_IsFalseForMovies()
    {
        string moviePath = Path.Combine(_tempDir, "next_episode_movie.mkv");
        File.WriteAllText(moviePath, "movie");
        var movie = new Movie { Title = "A Movie" };
        await _movieRepository.InsertAsync(movie);

        using var vm = CreateViewModel();
        await vm.InitializeAsync(moviePath, movie.Id);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);

        Assert.False(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task NextEpisodeButtonVisibility_IsFalseForFinalEpisodes()
    {
        var sequence = await CreateEpisodeSequenceAsync(includeNextEpisode: false);
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);

        Assert.False(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task NextEpisodeButtonVisibility_IsFalseWhenTheImmediateNextFileIsUnavailable()
    {
        var sequence = await CreateEpisodeSequenceAsync(createNextFile: false);
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);

        Assert.False(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task PlayNextEpisodeAsync_UsesRepositoryOrderingInTheSamePlayerService()
    {
        var sequence = await CreateEpisodeSequenceAsync();
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);
        Assert.True(vm.IsNextEpisodeButtonVisible);

        await vm.PlayNextEpisodeAsync();

        Assert.Equal(2, _fakePlayer.OpenMediaCallCount);
        Assert.Equal(sequence.NextFilePath, _fakePlayer.LastOpenedFile);
        Assert.Equal(sequence.NextEpisodeId, vm.EpisodeId);
        Assert.False(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task PlayNextEpisodeAsync_DoesNotOpenFileRemovedAfterButtonBecameVisible()
    {
        var sequence = await CreateEpisodeSequenceAsync();
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);
        Assert.True(vm.IsNextEpisodeButtonVisible);
        File.Delete(sequence.NextFilePath);

        await vm.PlayNextEpisodeAsync();

        Assert.Equal(1, _fakePlayer.OpenMediaCallCount);
        Assert.False(vm.IsNextEpisodeButtonVisible);
    }

    [Fact]
    public async Task PlayNextEpisodeAsync_IgnoresRepeatedConcurrentClicks()
    {
        var sequence = await CreateEpisodeSequenceAsync();
        using var vm = CreateViewModel();
        await vm.InitializeAsync(sequence.CurrentFilePath, episodeId: sequence.CurrentEpisodeId);
        _fakePlayer.SimulateDurationChanged(300_000);
        _fakePlayer.SimulatePositionChanged(250_000, 250_000f / 300_000f);

        await Task.WhenAll(vm.PlayNextEpisodeAsync(), vm.PlayNextEpisodeAsync());

        Assert.Equal(2, _fakePlayer.OpenMediaCallCount);
        Assert.Equal(sequence.NextFilePath, _fakePlayer.LastOpenedFile);
        Assert.Equal(sequence.NextEpisodeId, vm.EpisodeId);
    }

    private async Task<(string CurrentFilePath, string NextFilePath, int CurrentEpisodeId, int NextEpisodeId)> CreateEpisodeSequenceAsync(
        bool includeNextEpisode = true,
        bool createNextFile = true)
    {
        var series = new Series { Title = "Ordered Episodes" };
        await _seriesRepository.InsertAsync(series);
        var seasonOne = new Season { SeriesId = series.Id, SeasonNumber = 1, Title = "Season 1" };
        await _seasonRepository.InsertAsync(seasonOne);
        var seasonTwo = new Season { SeriesId = series.Id, SeasonNumber = 2, Title = "Season 2" };
        await _seasonRepository.InsertAsync(seasonTwo);

        var currentEpisode = new Episode
        {
            SeriesId = series.Id,
            SeasonId = seasonOne.Id,
            EpisodeNumber = 1,
            Title = "Current"
        };
        var nextEpisode = new Episode
        {
            SeriesId = series.Id,
            SeasonId = seasonOne.Id,
            EpisodeNumber = 2,
            Title = "Next"
        };
        var laterEpisode = new Episode
        {
            SeriesId = series.Id,
            SeasonId = seasonTwo.Id,
            EpisodeNumber = 1,
            Title = "Later"
        };

        // Insert in a different order from playback order to confirm the repository ordering is reused.
        if (includeNextEpisode)
        {
            await _episodeRepository.InsertAsync(laterEpisode);
            await _episodeRepository.InsertAsync(nextEpisode);
        }
        await _episodeRepository.InsertAsync(currentEpisode);

        var currentFilePath = Path.Combine(_tempDir, $"current_{Guid.NewGuid():N}.mkv");
        File.WriteAllText(currentFilePath, "current episode");
        await _mediaFileRepository.InsertAsync(new MediaFile
        {
            EpisodeId = currentEpisode.Id,
            FilePath = currentFilePath,
            FileName = Path.GetFileName(currentFilePath),
            FileExtension = ".mkv"
        });

        var nextFilePath = Path.Combine(_tempDir, $"next_{Guid.NewGuid():N}.mkv");
        if (includeNextEpisode)
        {
            if (createNextFile)
            {
                File.WriteAllText(nextFilePath, "next episode");
            }
            await _mediaFileRepository.InsertAsync(new MediaFile
            {
                EpisodeId = nextEpisode.Id,
                FilePath = nextFilePath,
                FileName = Path.GetFileName(nextFilePath),
                FileExtension = ".mkv"
            });
        }

        return (currentFilePath, nextFilePath, currentEpisode.Id, nextEpisode.Id);
    }

    [Fact]
    public async Task InitializeAsync_WithSavedProgress_RestoresResumePosition()
    {
        var testFile = Path.Combine(_tempDir, "Dune.2021.mkv");
        File.WriteAllBytes(testFile, new byte[64]);

        var movie = new Movie { Title = "Dune", ReleaseYear = 2021 };
        await _movieRepository.InsertAsync(movie);

        var mediaFile = new MediaFile
        {
            MovieId = movie.Id,
            FilePath = testFile,
            FileName = "Dune.2021.mkv",
            FileExtension = ".mkv"
        };
        await _mediaFileRepository.InsertAsync(mediaFile);

        // Saved progress: 45 minutes into 2 hour film
        long posTicks = TimeSpan.FromMinutes(45).Ticks;
        long durTicks = TimeSpan.FromHours(2).Ticks;
        await _progressRepository.SaveProgressAsync(mediaFile.Id, movie.Id, posTicks, durTicks, false);

        var vm = CreateViewModel();
        await vm.InitializeAsync(testFile, movie.Id);

        long expectedResumeMs = posTicks / TimeSpan.TicksPerMillisecond;
        Assert.Equal(expectedResumeMs, _fakePlayer.LastStartPositionMs);
    }

    [Fact]
    public void PlayPauseCommand_TogglesServiceState()
    {
        var vm = CreateViewModel();

        vm.PlayPauseCommand.Execute(null);
        Assert.True(_fakePlayer.TogglePlayPauseCalled);
    }

    [Fact]
    public void SeekForwardAndBackward_CallsServiceWithCorrectDeltas()
    {
        var vm = CreateViewModel();

        vm.SeekForwardCommand.Execute(null);
        Assert.Equal(10000, _fakePlayer.LastSeekRelativeDelta);

        vm.SeekBackwardCommand.Execute(null);
        Assert.Equal(-10000, _fakePlayer.LastSeekRelativeDelta);
    }

    [Fact]
    public void VolumeAndMute_UpdatesServiceAndNotifiesProperties()
    {
        var vm = CreateViewModel();

        vm.SetVolume(75);
        Assert.Equal(75, _fakePlayer.Volume);
        Assert.Equal(75, vm.Volume);

        vm.ToggleMuteCommand.Execute(null);
        Assert.True(_fakePlayer.IsMuted);
        Assert.True(vm.IsMuted);
    }

    [Fact]
    public void ToggleFullscreen_UpdatesPropertyAndFiresEvent()
    {
        var vm = CreateViewModel();
        bool? toggledState = null;
        vm.FullscreenToggled += val => toggledState = val;

        vm.ToggleFullscreenCommand.Execute(null);

        Assert.True(vm.IsFullscreen);
        Assert.True(toggledState);
    }

    [Fact]
    public void BackCommand_StopsPlayerAndRaisesNavigation()
    {
        var vm = CreateViewModel();
        string? navigationTarget = null;
        vm.NavigationRequested += target => navigationTarget = target;

        vm.BackCommand.Execute(null);

        Assert.True(_fakePlayer.StopCalled);
        Assert.Equal("Movies", navigationTarget);
    }

    [Fact]
    public async Task NavigateHomeCommand_StopsPlayerAndRaisesHomeNavigation()
    {
        var vm = CreateViewModel();
        string? navigationTarget = null;
        vm.NavigationRequested += target => navigationTarget = target;

        vm.NavigateHomeCommand.Execute(null);
        for (int i = 0; i < 100 && navigationTarget == null; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(_fakePlayer.StopCalled);
        Assert.Equal("Home", navigationTarget);
    }

    [Fact]
    public async Task Dispose_AfterAwaitedStop_DoesNotQueueAnotherFireAndForgetStop()
    {
        var vm = CreateViewModel();

        await vm.StopPlaybackAsync();
        Assert.Equal(1, _fakePlayer.StopCallCount);

        vm.Dispose();

        Assert.Equal(1, _fakePlayer.StopCallCount);
    }

    [Fact]
    public void TrackSelection_CallsServiceAndClosesMenus()
    {
        var vm = CreateViewModel();
        vm.IsAudioMenuOpen = true;
        vm.IsSubtitleMenuOpen = true;

        var audioTrack = new PlayerTrackInfo(2, "English 5.1", "en", false);
        vm.SelectAudioTrackCommand.Execute(audioTrack);
        Assert.Equal(2, _fakePlayer.LastAudioTrackId);
        Assert.False(vm.IsAudioMenuOpen);

        var subTrack = new PlayerTrackInfo(1, "English CC", "en", false);
        vm.SelectSubtitleTrackCommand.Execute(subTrack);
        Assert.Equal(1, _fakePlayer.LastSubtitleTrackId);
        Assert.False(vm.IsSubtitleMenuOpen);

        // Selecting the Off track disables subtitles through the same existing path.
        var offTrack = new PlayerTrackInfo(-1, "Off", "None", true);
        vm.IsSubtitleMenuOpen = true;
        vm.SelectSubtitleTrackCommand.Execute(offTrack);
        Assert.Equal(-1, _fakePlayer.LastSubtitleTrackId);
        Assert.False(vm.IsSubtitleMenuOpen);
    }

    [Fact]
    public void SeekToRatio_ClampsWithinValidRange()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(100_000); // 100 seconds

        // Under-bounds: negative ratio clamped to 0.0
        vm.SeekToRatio(-0.5);
        Assert.Equal(0.0, vm.ProgressRatio);
        Assert.Equal(0, _fakePlayer.PositionMs);
        Assert.Equal("00:00", vm.CurrentTimeDisplay);

        // Over-bounds: ratio > 1.0 clamped to 1.0
        vm.SeekToRatio(1.5);
        Assert.Equal(1.0, vm.ProgressRatio);
        Assert.Equal(100_000, _fakePlayer.PositionMs);
        Assert.Equal("01:40", vm.CurrentTimeDisplay);

        // Valid mid-point: 40%
        vm.SeekToRatio(0.4);
        Assert.Equal(0.4, vm.ProgressRatio, 3);
        Assert.Equal(40_000, _fakePlayer.PositionMs);
        Assert.Equal("00:40", vm.CurrentTimeDisplay);
        Assert.Equal("-01:00", vm.RemainingTimeDisplay);
    }

    [Fact]
    public void ScrubbingLifecycle_UpdatesDisplaysAndSuppressesExternalPositionEvents()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(200_000); // 200 seconds

        // 1. Begin seek
        vm.BeginSeek();
        Assert.True(vm.IsDraggingSlider);

        // 2. Drag preview to 75%
        vm.SeekPreview(0.75);
        Assert.Equal(0.75, vm.ProgressRatio);
        Assert.Equal(150_000, vm.PositionMs);
        Assert.Equal("02:30", vm.CurrentTimeDisplay);
        Assert.Equal("-00:50", vm.RemainingTimeDisplay);
        Assert.Equal(150_000, _fakePlayer.PositionMs);

        // 3. Player fires background position update (e.g. from prior playback) - MUST be suppressed while dragging!
        _fakePlayer.SimulatePositionChanged(20_000, 0.1f);
        Assert.Equal(0.75, vm.ProgressRatio);
        Assert.Equal("02:30", vm.CurrentTimeDisplay);

        // 4. End seek at 80%
        vm.EndSeek(0.80);
        Assert.False(vm.IsDraggingSlider);
        Assert.Equal(0.80, vm.ProgressRatio, 3);
        Assert.Equal(160_000, vm.PositionMs);
        Assert.Equal("02:40", vm.CurrentTimeDisplay);
        Assert.Equal(160_000, _fakePlayer.PositionMs);

        // 5. Subsequent player position updates are accepted now that drag has ended
        _fakePlayer.SimulatePositionChanged(162_000, 0.81f);
        Assert.Equal(0.81f, (float)vm.ProgressRatio, 2);
        Assert.Equal("02:42", vm.CurrentTimeDisplay);
    }

    [Fact]
    public void SeekToRatio_WhenDurationIsZero_DoesNotThrow()
    {
        var vm = CreateViewModel();
        Assert.Equal(0, vm.DurationMs);

        // Should safely no-op without exception
        vm.SeekToRatio(0.5);
        Assert.Equal(0, _fakePlayer.PositionMs);

        vm.BeginSeek();
        vm.SeekPreview(0.5);
        vm.EndSeek(0.5);
        Assert.Equal(0, _fakePlayer.PositionMs);
    }

    [Fact]
    public void SeekRelative_UpdatesDisplaysImmediately()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(120_000); // 2 mins
        vm.SeekToRatio(0.5); // At 60s
        Assert.Equal(60_000, vm.PositionMs);

        // Seek +10s
        vm.SeekRelative(10_000);
        Assert.Equal(70_000, vm.PositionMs);
        Assert.Equal("01:10", vm.CurrentTimeDisplay);
        Assert.Equal("-00:50", vm.RemainingTimeDisplay);
        Assert.Equal(10_000, _fakePlayer.LastSeekRelativeDelta);

        // Seek -20s
        vm.SeekRelative(-20_000);
        Assert.Equal(50_000, vm.PositionMs);
        Assert.Equal("00:50", vm.CurrentTimeDisplay);
        Assert.Equal("-01:10", vm.RemainingTimeDisplay);
        Assert.Equal(-20_000, _fakePlayer.LastSeekRelativeDelta);
    }

    [Fact]
    public void SeekWhilePaused_PreservesPausedState()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(180_000); // 3 mins
        _fakePlayer.Pause();

        Assert.False(vm.IsPlaying);
        Assert.True(vm.IsPaused);

        vm.SeekToRatio(0.35);

        Assert.False(vm.IsPlaying);
        Assert.True(vm.IsPaused);
        Assert.Equal("01:03", vm.CurrentTimeDisplay);
    }

    [Fact]
    public void SeekRelative_BoundaryClamping_DoesNotExceedZeroOrDuration()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(60_000); // 1 min
        vm.SeekToRatio(0.08); // 4.8s
        Assert.Equal(4_800, vm.PositionMs);

        // Seek backward beyond 0
        vm.SeekRelative(-10_000);
        Assert.Equal(0, vm.PositionMs);
        Assert.Equal("00:00", vm.CurrentTimeDisplay);
        Assert.Equal("-01:00", vm.RemainingTimeDisplay);

        // Seek forward beyond duration
        vm.SeekRelative(70_000);
        Assert.Equal(60_000, vm.PositionMs);
        Assert.Equal("01:00", vm.CurrentTimeDisplay);
        Assert.Equal("-00:00", vm.RemainingTimeDisplay);
    }

    [Fact]
    public void RapidSequentialSeeks_UpdatesDisplayToLatestTarget()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(300_000); // 5 mins

        // Simulate 4 rapid user timeline clicks
        vm.SeekToRatio(0.1);
        vm.SeekToRatio(0.3);
        vm.SeekToRatio(0.6);
        vm.SeekToRatio(0.85);

        Assert.Equal(0.85, vm.ProgressRatio, 3);
        Assert.Equal(255_000, vm.PositionMs);
        Assert.Equal(255_000, _fakePlayer.PositionMs);
        Assert.Equal("04:15", vm.CurrentTimeDisplay);
        Assert.Equal("-00:45", vm.RemainingTimeDisplay);
    }

    [Fact]
    public void PlaybackSpeed_IncrementsDecrementsAndClampsBetween01And20()
    {
        var vm = CreateViewModel();

        // Default 1.0x
        Assert.Equal(1.0f, vm.PlaybackRate);
        Assert.Equal("1.0x", vm.PlaybackRateDisplay);

        // Increase speed keeps the existing HUD path for the on-screen speed buttons
        vm.IncreaseSpeedCommand.Execute(null);
        Assert.Equal(1.1f, vm.PlaybackRate);
        Assert.Equal("1.1x", vm.PlaybackRateDisplay);
        Assert.True(vm.IsSpeedHudVisible);
        Assert.Equal("1.1x", vm.SpeedHudText);

        // Decrease speed twice
        vm.DecreaseSpeedCommand.Execute(null);
        vm.DecreaseSpeedCommand.Execute(null);
        Assert.Equal(0.9f, vm.PlaybackRate);
        Assert.Equal("0.9x", vm.PlaybackRateDisplay);

        // Upper clamp at 2.0x
        vm.SetPlaybackRate(2.5f);
        Assert.Equal(2.0f, vm.PlaybackRate);

        // Lower clamp at 0.1x
        vm.SetPlaybackRate(0.05f);
        Assert.Equal(0.1f, vm.PlaybackRate);
    }

    [Fact]
    public void KeyboardVolumeStep_ShowsResultingLevelWithoutRevealingTheFullHud()
    {
        var vm = CreateViewModel();
        vm.IsControlsVisible = false;

        vm.StepVolume(5);

        Assert.Equal(105, vm.Volume);
        Assert.False(vm.IsControlsVisible); // the full HUD must stay hidden
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal(HudFeedbackKind.Volume, vm.HudFeedbackKind);
        Assert.Equal("105%", vm.HudFeedbackText);
        Assert.Equal(vm.VolumeGlyph, vm.HudFeedbackGlyph);

        vm.StepVolume(-5);
        Assert.Equal(100, vm.Volume);
        Assert.Equal("100%", vm.HudFeedbackText);
    }

    [Fact]
    public void KeyboardSeekStep_ShowsDirectionAndActualSecondsWithoutRevealingTheFullHud()
    {
        var vm = CreateViewModel();
        _fakePlayer.SimulateDurationChanged(120_000);
        vm.SeekToRatio(0.5);
        vm.IsControlsVisible = false;

        vm.StepSeek(10000);

        Assert.False(vm.IsControlsVisible);
        Assert.Equal(70_000, vm.PositionMs);
        Assert.Equal(10_000, _fakePlayer.LastSeekRelativeDelta);
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal(HudFeedbackKind.SeekForward, vm.HudFeedbackKind);
        Assert.Equal("+10s", vm.HudFeedbackText);

        vm.StepSeek(-5000);
        Assert.Equal(HudFeedbackKind.SeekBackward, vm.HudFeedbackKind);
        Assert.Equal("-5s", vm.HudFeedbackText);

        vm.StepSeek(30000);
        Assert.Equal(HudFeedbackKind.SeekForward, vm.HudFeedbackKind);
        Assert.Equal("+30s", vm.HudFeedbackText);
    }

    [Fact]
    public void RepeatedKeyboardInput_UpdatesTheSameIndicatorInsteadOfStacking()
    {
        var vm = CreateViewModel();

        vm.StepVolume(5);
        vm.StepVolume(5);
        vm.StepVolume(5);

        // One indicator, one property, always the latest value
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal("115%", vm.HudFeedbackText);
        Assert.Equal(HudFeedbackKind.Volume, vm.HudFeedbackKind);
    }

    [Fact]
    public void KeyboardSpeedStep_ShowsResultingRateWithoutRevealingTheFullHud()
    {
        var vm = CreateViewModel();
        vm.IsControlsVisible = false;

        vm.StepSpeed(0.1f);
        Assert.Equal(1.1f, vm.PlaybackRate);
        Assert.False(vm.IsControlsVisible);
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal(HudFeedbackKind.Speed, vm.HudFeedbackKind);
        Assert.Equal("1.1x", vm.HudFeedbackText);

        vm.StepSpeed(0.1f);
        Assert.Equal(1.2f, vm.PlaybackRate);
        Assert.Equal("1.2x", vm.HudFeedbackText);
    }

    [Fact]
    public void KeyboardSpeedStep_ClampsAtLimitsAndReportsTheAcceptedRate()
    {
        var vm = CreateViewModel();
        vm.IsControlsVisible = false;

        vm.StepPlaybackRate(2.5f);
        Assert.Equal(2.0f, vm.PlaybackRate);
        Assert.Equal("2.0x", vm.HudFeedbackText);

        vm.StepPlaybackRate(0.05f);
        Assert.Equal(0.1f, vm.PlaybackRate);
        Assert.Equal("0.1x", vm.HudFeedbackText);
    }

    [Fact]
    public async Task KeyboardFeedback_RepeatedInputRestartsItsDismissalTimeout()
    {
        var vm = CreateViewModel();

        vm.StepVolume(5);
        await Task.Delay(350);
        vm.StepVolume(5);

        // 350 ms after the second input, the first timeout must not have dismissed the indicator.
        await Task.Delay(350);
        Assert.True(vm.IsHudFeedbackVisible);
        Assert.Equal("110%", vm.HudFeedbackText);

        await Task.Delay(550);
        Assert.False(vm.IsHudFeedbackVisible);
    }

    [Fact]
    public void NonKeyboardAdjustments_ClearStaleKeyboardFeedback()
    {
        var vm = CreateViewModel();
        vm.IsControlsVisible = false;

        vm.StepVolume(5);
        Assert.True(vm.IsHudFeedbackVisible);
        vm.SetVolume(90);
        Assert.False(vm.IsHudFeedbackVisible);

        vm.IsControlsVisible = false;
        vm.StepSeek(10_000);
        Assert.True(vm.IsHudFeedbackVisible);
        vm.SeekRelative(5_000);
        Assert.False(vm.IsHudFeedbackVisible);

        vm.IsControlsVisible = false;
        vm.StepSpeed(0.1f);
        Assert.True(vm.IsHudFeedbackVisible);
        vm.SetPlaybackRate(1.5f);
        Assert.False(vm.IsHudFeedbackVisible);
    }

    [Fact]
    public async Task KeyboardFeedback_HidesItselfAfterTheDismissalTimeout()
    {
        var vm = CreateViewModel();

        vm.StepVolume(5);
        Assert.True(vm.IsHudFeedbackVisible);

        // Dismissal is a one-shot timer, not a polling loop
        await Task.Delay(1200);

        Assert.False(vm.IsHudFeedbackVisible);
    }

    [Fact]
    public void KeyboardFeedback_IsCancelledWhenThePlaybackViewCloses()
    {
        var vm = CreateViewModel();

        vm.StepSeek(10000);
        Assert.True(vm.IsHudFeedbackVisible);

        // Mirrors PlayerView tearing down on Unload or visibility loss
        vm.HideHudFeedback(immediate: true);

        Assert.False(vm.IsHudFeedbackVisible);

        // Disposing must not leave a live timer behind or throw
        vm.Dispose();
    }

    [Fact]
    public void TwoPlaybackWindows_ReportTheirOwnFeedbackIndependently()
    {
        var first = CreateViewModel();
        // Each playback window has its own player service, so its player events stay isolated too.
        using var second = new PlayerViewModel(
            new FakeVlcPlayerService(),
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance,
            episodeRepository: _episodeRepository,
            seriesRepository: _seriesRepository,
            seasonRepository: _seasonRepository);

        first.StepVolume(5);
        Assert.Equal("105%", first.HudFeedbackText);
        Assert.True(first.IsHudFeedbackVisible);

        // The second window has not been touched: no feedback leaks across windows
        Assert.False(second.IsHudFeedbackVisible);
        Assert.NotEqual("105%", second.HudFeedbackText);

        second.StepVolume(-5);
        Assert.Equal("95%", second.HudFeedbackText);
        Assert.Equal("105%", first.HudFeedbackText);
    }

    [Fact]
    public void Volume_Supports0To200Percent_ClampsCorrectly_AndRestoresOnMuteToggle()
    {
        var vm = CreateViewModel();

        // Default 100%
        Assert.Equal(100, vm.Volume);
        Assert.Equal("100%", vm.VolumePercentDisplay);

        // Amplification up to 200%
        vm.SetVolume(150);
        Assert.Equal(150, vm.Volume);
        Assert.Equal("150%", vm.VolumePercentDisplay);

        // Upper clamp at 200%
        vm.SetVolume(250);
        Assert.Equal(200, vm.Volume);
        Assert.Equal("200%", vm.VolumePercentDisplay);

        // Lower clamp at 0%
        vm.SetVolume(-10);
        Assert.Equal(0, vm.Volume);
        Assert.Equal("0%", vm.VolumePercentDisplay);

        // Increment volume
        vm.IncreaseVolume(25);
        Assert.Equal(25, vm.Volume);

        // Toggle mute
        vm.ToggleMuteCommand.Execute(null);
        Assert.True(vm.IsMuted);

        vm.ToggleMuteCommand.Execute(null);
        Assert.False(vm.IsMuted);
    }
    [Fact]
    public async Task PlayerViewModel_PlaylistQueue_SupportsNextAndPreviousNavigation()
    {
        var file1 = Path.Combine(_tempDir, "p1.mkv");
        var file2 = Path.Combine(_tempDir, "p2.mkv");
        File.WriteAllText(file1, "mock1");
        File.WriteAllText(file2, "mock2");

        var vm = new PlayerViewModel(
            _fakePlayer,
            _movieRepository,
            _mediaFileRepository,
            _progressRepository,
            NullLogger<PlayerViewModel>.Instance);

        var queue = new List<(string FilePath, int? MovieId, string Title)>
        {
            (file1, 1, "Movie 1"),
            (file2, 2, "Movie 2")
        };

        await vm.InitializeWithPlaylistAsync(file1, 1, queue, 0);

        Assert.True(vm.HasPlaylistQueue);
        Assert.True(vm.HasNextInPlaylist);
        Assert.False(vm.HasPreviousInPlaylist);
        Assert.Equal("1 of 2", vm.PlaylistProgressDisplay);

        // Advance to next
        await vm.PlayNextInPlaylistAsync();

        Assert.False(vm.HasNextInPlaylist);
        Assert.True(vm.HasPreviousInPlaylist);
        Assert.Equal("2 of 2", vm.PlaylistProgressDisplay);
        Assert.Equal(file2, _fakePlayer.LastOpenedFile);

        // Go back to previous
        await vm.PlayPreviousInPlaylistAsync();

        Assert.True(vm.HasNextInPlaylist);
        Assert.False(vm.HasPreviousInPlaylist);
        Assert.Equal("1 of 2", vm.PlaylistProgressDisplay);
        Assert.Equal(file1, _fakePlayer.LastOpenedFile);
    }

    [Fact]
    public void HudVisibilityChanges_NotifyPlayerViewToSynchronizeCursor()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        var visibilityChanges = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsControlsVisible))
            {
                visibilityChanges.Add(vm.IsControlsVisible);
            }
        };

        vm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        vm.TriggerInteraction();

        Assert.Equal(new[] { false, true }, visibilityChanges);
    }

    [Fact]
    public void HudAutoHide_TimeoutIsExactly1000Milliseconds()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);

        Assert.Equal(TimeSpan.FromMilliseconds(1000), PlayerViewModel.HudInactivityTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), fakeTimer.Interval);

        using var realTimer = new SingleShotHudInactivityTimer();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), realTimer.Interval);
    }

    [Fact]
    public void HudAutoHide_PlayingUsesOneSecondAndPausedUsesTenSeconds()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), PlayerViewModel.HudPausedInactivityTimeout);

        _fakePlayer.Play();
        vm.TriggerInteraction();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), fakeTimer.Interval);

        _fakePlayer.Pause();
        vm.TriggerInteraction();
        Assert.Equal(TimeSpan.FromMilliseconds(10000), fakeTimer.Interval);
        Assert.True(fakeTimer.IsRunning);
    }

    [Fact]
    public void HudAutoHide_PausingSwitchesToTenSecondDelayAndResumingRestoresOneSecond()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();
        vm.TriggerInteraction();

        _fakePlayer.Pause();
        Assert.Equal(TimeSpan.FromMilliseconds(10000), fakeTimer.Interval);
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);

        _fakePlayer.Play();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), fakeTimer.Interval);
        Assert.True(fakeTimer.IsRunning);
    }

    [Fact]
    public void HudAutoHide_PlaybackTransitionDoesNotShowAHiddenHud()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();
        vm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        _fakePlayer.Pause();

        Assert.False(vm.IsControlsVisible);
        Assert.False(fakeTimer.IsRunning);
    }

    [Fact]
    public void HudAutoHide_PausedHudStaysVisibleBeyondOneSecondWhileInteractionResetsTheTimer()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Pause();
        vm.TriggerInteraction();

        // A pointer or HUD interaction reruns the countdown, so a paused HUD stays up for the full delay.
        for (int i = 0; i < 5; i++)
        {
            vm.TriggerInteraction();
        }

        Assert.True(vm.IsControlsVisible);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), fakeTimer.Interval);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public void HudAutoHide_MultiplePlayerViewModelsKeepIndependentDelays()
    {
        // Each playback window owns its own player service and HUD timer, so their delays never interact.
        var mainPlayer = new FakeVlcPlayerService();
        var secondaryPlayer = new FakeVlcPlayerService();
        var mainTimer = new FakeHudInactivityTimer();
        var secondaryTimer = new FakeHudInactivityTimer();
        using var mainVm = new PlayerViewModel(
            mainPlayer, _movieRepository, _mediaFileRepository, _progressRepository,
            NullLogger<PlayerViewModel>.Instance, hudInactivityTimer: mainTimer);
        using var secondaryVm = new PlayerViewModel(
            secondaryPlayer, _movieRepository, _mediaFileRepository, _progressRepository,
            NullLogger<PlayerViewModel>.Instance, hudInactivityTimer: secondaryTimer);

        mainPlayer.Play();
        secondaryPlayer.Pause();
        mainVm.TriggerInteraction();
        secondaryVm.TriggerInteraction();

        Assert.Equal(TimeSpan.FromMilliseconds(1000), mainTimer.Interval);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), secondaryTimer.Interval);

        // Hiding the playing window must not affect the paused window's countdown.
        mainTimer.SimulateElapsed();
        Assert.False(mainVm.IsControlsVisible);
        Assert.True(secondaryVm.IsControlsVisible);
        Assert.True(secondaryTimer.IsRunning);
    }

    [Fact]
    public void HudAutoHide_HidesAfterTimeout_BothWhenPlayingAndWhenPaused()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();

        vm.TriggerInteraction();
        Assert.True(vm.IsPlaying);
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        _fakePlayer.Pause();
        vm.TriggerInteraction();
        Assert.False(vm.IsPlaying);
        Assert.True(vm.IsPaused);
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), fakeTimer.Interval);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public void HudAutoHide_RepeatedActivity_ResetsWithoutDuplicateTimers()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();

        vm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        int beforeResets = fakeTimer.StartOrResetCount;
        for (int i = 0; i < 25; i++)
        {
            vm.TriggerInteraction();
        }

        Assert.True(vm.IsControlsVisible);
        Assert.Equal(beforeResets + 25, fakeTimer.StartOrResetCount);
        Assert.Equal(1, fakeTimer.SubscriberCount);
        Assert.True(fakeTimer.IsRunning);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        using var realTimer = new SingleShotHudInactivityTimer();
        for (int i = 0; i < 50; i++)
        {
            realTimer.StartOrReset();
        }
        realTimer.Stop();
    }

    [Fact]
    public void HudAutoHide_ClickingPlay_RevealsHudResetsTimer_AndAutoHidesAfter1000ms()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Pause();

        vm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        int resetsBefore = fakeTimer.StartOrResetCount;
        vm.PlayPauseCommand.Execute(null);

        Assert.True(_fakePlayer.IsPlaying);
        Assert.True(vm.IsPlaying);
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), fakeTimer.Interval);
        Assert.Equal(resetsBefore + 1, fakeTimer.StartOrResetCount);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public void HudAutoHide_ClickingPause_RevealsHudResetsTimer_AndAutoHidesAfter10000ms()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();

        vm.TriggerInteraction();
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        int resetsBefore = fakeTimer.StartOrResetCount;
        vm.PlayPauseCommand.Execute(null);

        Assert.False(_fakePlayer.IsPlaying);
        Assert.True(vm.IsPaused);
        Assert.True(vm.IsControlsVisible);
        Assert.True(fakeTimer.IsRunning);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), fakeTimer.Interval);
        Assert.Equal(resetsBefore + 1, fakeTimer.StartOrResetCount);

        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public void HudAutoHide_SeekVolumeSpeedAndFullscreen_RevealHudAndResetTimer()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.SimulateDurationChanged(120_000);
        _fakePlayer.Play();

        var interactions = new Action[]
        {
            () => vm.SeekForwardCommand.Execute(null),
            () => vm.SeekBackwardCommand.Execute(null),
            () => vm.SeekForward5sCommand.Execute(null),
            () => vm.SeekBackward5sCommand.Execute(null),
            () => vm.SeekToPercentage(50),
            () => vm.IncreaseVolume(5),
            () => vm.DecreaseVolume(5),
            () => vm.ToggleMuteCommand.Execute(null),
            () => vm.IncreaseSpeedCommand.Execute(null),
            () => vm.DecreaseSpeedCommand.Execute(null),
            () => vm.ToggleFullscreenCommand.Execute(null)
        };

        foreach (var interact in interactions)
        {
            vm.TriggerInteraction();
            fakeTimer.SimulateElapsed();
            Assert.False(vm.IsControlsVisible);

            int resetsBefore = fakeTimer.StartOrResetCount;
            interact();

            Assert.True(vm.IsControlsVisible);
            Assert.True(fakeTimer.IsRunning);
            Assert.True(fakeTimer.StartOrResetCount > resetsBefore);

            fakeTimer.SimulateElapsed();
            Assert.False(vm.IsControlsVisible);
        }
    }

    [Fact]
    public void HudAutoHide_ActiveControlInteractionsAndMenus_PreventPrematureHide()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.SimulateDurationChanged(120_000);
        _fakePlayer.Play();

        // 1. Timeline slider drag prevents premature hide
        vm.BeginSeek();
        vm.SeekPreview(0.4);
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);

        vm.EndSeek(0.5);
        Assert.True(fakeTimer.IsRunning);
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        // 2. Active control hold (e.g. volume slider) prevents premature hide
        vm.BeginControlInteraction();
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);

        vm.EndControlInteraction();
        Assert.True(fakeTimer.IsRunning);
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        // 3. Open menus keep HUD visible; closing starts fresh 1000ms countdown
        vm.IsAudioMenuOpen = true;
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);
        vm.IsAudioMenuOpen = false;
        Assert.True(fakeTimer.IsRunning);
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        vm.IsSubtitleMenuOpen = true;
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);
        vm.IsSubtitleMenuOpen = false;
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);

        vm.IsInfoOpen = true;
        fakeTimer.SimulateElapsed();
        Assert.True(vm.IsControlsVisible);
        vm.IsInfoOpen = false;
        fakeTimer.SimulateElapsed();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public void HudAutoHide_StaleTimerCallbackAfterNewActivity_DoesNotPrematurelyHide()
    {
        var dispatcher = new QueuedTestDispatcherService();
        var fakeTimer = new FakeHudInactivityTimer();
        using var vm = CreateViewModel(dispatcher: dispatcher, hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();

        vm.TriggerInteraction();
        dispatcher.Flush();
        Assert.True(vm.IsControlsVisible);

        // Timer elapses on background thread and queues UI callback before UI processes reset
        fakeTimer.SimulateElapsed();
        Assert.Equal(1, dispatcher.PendingCount);

        // User interacts again before stale UI callback runs
        vm.TriggerInteraction();
        dispatcher.Flush();

        Assert.True(vm.IsControlsVisible);

        // Only the new countdown expiration hides the HUD
        fakeTimer.SimulateElapsed();
        dispatcher.Flush();
        Assert.False(vm.IsControlsVisible);
    }

    [Fact]
    public async Task HudAutoHide_StopAndDispose_StopTimerAndCleanUpSubscriptions()
    {
        var fakeTimer = new FakeHudInactivityTimer();
        var vm = CreateViewModel(hudInactivityTimer: fakeTimer);
        _fakePlayer.Play();

        vm.TriggerInteraction();
        Assert.True(fakeTimer.IsRunning);

        await vm.StopPlaybackAsync();
        Assert.False(fakeTimer.IsRunning);
        Assert.True(fakeTimer.StopCount >= 1);

        vm.Dispose();
        Assert.True(fakeTimer.IsDisposed);
        Assert.Equal(0, fakeTimer.SubscriberCount);

        // Post-dispose late tick / call safely no-ops
        fakeTimer.SimulateStaleElapsedAfterReset();
        vm.TriggerInteraction();
    }
}

internal sealed class FakeHudInactivityTimer : IHudInactivityTimer
{
    public TimeSpan Interval { get; set; }
    public bool IsRunning { get; private set; }
    public int StartOrResetCount { get; private set; }
    public int StopCount { get; private set; }
    public bool IsDisposed { get; private set; }
    public int SubscriberCount => Elapsed?.GetInvocationList().Length ?? 0;

    public event EventHandler? Elapsed;

    public void StartOrReset()
    {
        if (IsDisposed) return;
        IsRunning = true;
        StartOrResetCount++;
    }

    public void Stop()
    {
        if (IsDisposed) return;
        IsRunning = false;
        StopCount++;
    }

    public void SimulateElapsed()
    {
        if (IsDisposed || !IsRunning) return;
        IsRunning = false;
        Elapsed?.Invoke(this, EventArgs.Empty);
    }

    public void SimulateStaleElapsedAfterReset()
    {
        Elapsed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        IsDisposed = true;
        IsRunning = false;
    }
}

internal sealed class QueuedTestDispatcherService : IDispatcherService
{
    private readonly Queue<Action> _queue = new();
    public int PendingCount => _queue.Count;

    public void RunOnUi(Action action)
    {
        _queue.Enqueue(action);
    }

    public void Flush()
    {
        while (_queue.Count > 0)
        {
            _queue.Dequeue().Invoke();
        }
    }
}

/// <summary>
/// Test fake implementing <see cref="IVlcPlayerService"/> for deterministic ViewModel testing.
/// </summary>
internal sealed class FakeVlcPlayerService : IVlcPlayerService
{
    public bool IsInitialized => true;
    public PlayerState State { get; set; } = PlayerState.Idle;
    public bool IsPlaying => State == PlayerState.Playing;
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public float PositionRatio { get; set; }
    public int Volume { get; set; } = 100;
    public bool IsMuted { get; set; }

    public string? LastOpenedFile { get; private set; }
    public int OpenMediaCallCount { get; private set; }
    public long LastStartPositionMs { get; private set; }
    public bool TogglePlayPauseCalled { get; private set; }
    public long LastSeekRelativeDelta { get; private set; }
    public bool StopCalled { get; private set; }
    public int StopCallCount { get; private set; }
    public int LastAudioTrackId { get; private set; } = -1;
    public int LastSubtitleTrackId { get; private set; } = -1;

    public IReadOnlyList<PlayerTrackInfo> AudioTracks { get; set; } = Array.Empty<PlayerTrackInfo>();
    public IReadOnlyList<PlayerTrackInfo> SubtitleTracks { get; set; } = Array.Empty<PlayerTrackInfo>();
    public int CurrentAudioTrackId => LastAudioTrackId;
    public int CurrentSubtitleTrackId => LastSubtitleTrackId;

    public string? ExternalAudioPath { get; set; }
    public string? ExternalSubtitlePath { get; set; }
    public long AudioDelayMs { get; set; }
    public SubtitleSettings CurrentSubtitleSettings { get; set; } = new();

#pragma warning disable CS0067
    public float PlaybackRate { get; set; } = 1.0f;

    public event Action<PlayerState>? StateChanged;
    public event Action<long, float>? PositionChanged;
    public event Action<long>? DurationChanged;
    public event Action? TracksChanged;
    public event Action<string>? PlaybackError;
    public event Action? MediaEnded;
    public event Action<long>? AudioDelayChanged;
    public event Action? SubtitleSettingsChanged;
    public event Action<float>? PlaybackRateChanged;
    public event Action<int, bool>? VolumeChanged;
#pragma warning restore CS0067

    public Task<bool> AddExternalAudioAsync(string audioFilePath)
    {
        ExternalAudioPath = audioFilePath;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveExternalAudioAsync()
    {
        ExternalAudioPath = null;
        return Task.FromResult(true);
    }

    public void SetAudioDelay(long delayMs)
    {
        AudioDelayMs = Math.Clamp(delayMs, -10000, 10000);
        AudioDelayChanged?.Invoke(AudioDelayMs);
    }

    public void AdjustAudioDelay(long deltaMs)
    {
        SetAudioDelay(AudioDelayMs + deltaMs);
    }

    public Task<bool> AddExternalSubtitleAsync(string subtitleFilePath)
    {
        ExternalSubtitlePath = subtitleFilePath;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveExternalSubtitleAsync()
    {
        ExternalSubtitlePath = null;
        return Task.FromResult(true);
    }

    public Task ApplySubtitleSettingsAsync(SubtitleSettings settings)
    {
        CurrentSubtitleSettings = settings;
        SubtitleSettingsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> OpenMediaAsync(string filePath, long startPositionMs = 0)
    {
        OpenMediaCallCount++;
        LastOpenedFile = filePath;
        LastStartPositionMs = startPositionMs;
        State = PlayerState.Playing;
        StateChanged?.Invoke(State);
        return Task.FromResult(true);
    }

    public void Play()
    {
        State = PlayerState.Playing;
        StateChanged?.Invoke(State);
    }

    public void Pause()
    {
        State = PlayerState.Paused;
        StateChanged?.Invoke(State);
    }

    public void TogglePlayPause()
    {
        TogglePlayPauseCalled = true;
        State = State == PlayerState.Playing ? PlayerState.Paused : PlayerState.Playing;
        StateChanged?.Invoke(State);
    }

    public void Stop()
    {
        StopCalled = true;
        StopCallCount++;
        State = PlayerState.Stopped;
        StateChanged?.Invoke(State);
    }

    public void Seek(long positionMs)
    {
        PositionMs = positionMs;
        if (DurationMs > 0)
        {
            PositionRatio = (float)positionMs / DurationMs;
        }
        PositionChanged?.Invoke(PositionMs, PositionRatio);
    }

    public void SimulateDurationChanged(long durationMs)
    {
        DurationMs = durationMs;
        DurationChanged?.Invoke(durationMs);
    }

    public void SimulatePositionChanged(long positionMs, float ratio)
    {
        PositionMs = positionMs;
        PositionRatio = ratio;
        PositionChanged?.Invoke(positionMs, ratio);
    }

    public void SeekRelative(long deltaMs)
    {
        LastSeekRelativeDelta = deltaMs;
    }

    public void SetVolume(int volume)
    {
        Volume = Math.Clamp(volume, 0, 200);
        VolumeChanged?.Invoke(Volume, IsMuted);
    }

    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        VolumeChanged?.Invoke(Volume, IsMuted);
    }

    public void SetPlaybackRate(float rate)
    {
        PlaybackRate = (float)Math.Round(Math.Clamp(rate, 0.1f, 2.0f), 1);
        PlaybackRateChanged?.Invoke(PlaybackRate);
    }

    public bool SetAudioTrack(int trackId)
    {
        LastAudioTrackId = trackId;
        return true;
    }

    public bool SetSubtitleTrack(int trackId)
    {
        LastSubtitleTrackId = trackId;
        return true;
    }

    public void SimulateMediaEnded()
    {
        MediaEnded?.Invoke();
    }

    public void Dispose()
    {
        Stop();
    }
}
