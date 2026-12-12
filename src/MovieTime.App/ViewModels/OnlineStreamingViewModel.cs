using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using MovieTime.App.Common;
using MovieTime.Core.Streaming;

namespace MovieTime.App.ViewModels;

/// <summary>
/// Coordinates user-initiated online source resolution, playback, and explicit downloads.
/// </summary>
public sealed class OnlineStreamingViewModel : ObservableObject, IDisposable
{
    private readonly IOnlineMediaService _mediaService;
    private readonly IOnlineMediaDownloadManager _downloadManager;
    private readonly IOnlineStreamingDialogService _dialogs;
    private CancellationTokenSource? _downloadCancellation;
    private string _url = string.Empty;
    private string _status = "Paste a public HTTP or HTTPS video link to begin.";
    private string? _errorMessage;
    private OnlineMediaSource? _currentSource;
    private bool _isBusy;
    private double _downloadProgress;
    private bool _isProgressIndeterminate;
    private bool _disposed;

    public event Action<OnlineMediaSource>? PlaybackRequested;
    public event Action<string>? NavigationRequested;

    public string Url
    {
        get => _url;
        set => SetProperty(ref _url, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public OnlineMediaSource? CurrentSource
    {
        get => _currentSource;
        private set
        {
            if (SetProperty(ref _currentSource, value))
            {
                OnPropertyChanged(nameof(HasCurrentSource));
                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(SourceTitle));
                OnPropertyChanged(nameof(SourceDetails));
            }
        }
    }

    public bool HasCurrentSource => CurrentSource != null;
    public bool CanDownload => CurrentSource != null && !IsBusy;
    public string SourceTitle => CurrentSource?.Title ?? string.Empty;
    public string SourceDetails => CurrentSource == null
        ? string.Empty
        : $"{CurrentSource.OriginalUri.Host}  ·  {CurrentSource.Format?.ToUpperInvariant() ?? "Online stream"}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanResolve));
                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(IsCancelVisible));
            }
        }
    }

    public bool CanResolve => !IsBusy;
    public bool IsCancelVisible => _downloadCancellation != null;

    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetProperty(ref _downloadProgress, Math.Clamp(value, 0, 100));
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public ICommand BackToHomeCommand { get; }
    public ICommand PlayOnlineCommand { get; }
    public ICommand PlayDirectCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }

    public OnlineStreamingViewModel(
        IOnlineMediaService mediaService,
        IOnlineMediaDownloadManager downloadManager,
        IOnlineStreamingDialogService dialogs)
    {
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _downloadManager = downloadManager ?? throw new ArgumentNullException(nameof(downloadManager));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));

        BackToHomeCommand = new RelayCommand(() => NavigationRequested?.Invoke("Home"));
        PlayOnlineCommand = new AsyncRelayCommand(ResolveAndPlayAsync, () => CanResolve);
        PlayDirectCommand = new RelayCommand(PlayDirect, () => CanResolve);
        DownloadCommand = new AsyncRelayCommand(DownloadAsync, () => CanDownload);
        CancelDownloadCommand = new RelayCommand(CancelDownload, () => _downloadCancellation != null);
    }

    public void PlayDirect()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        ErrorMessage = null;
        if (!TryParseSourceUri(Url, out var sourceUri))
        {
            CurrentSource = null;
            ErrorMessage = "Enter a valid HTTP or HTTPS URL without embedded login credentials.";
            Status = "The link could not be used.";
            return;
        }

        var source = OnlineMediaSource.Direct(sourceUri);
        CurrentSource = source;
        Status = "Opening direct URL in River’s player…";
        PlaybackRequested?.Invoke(source);
        Status = "Playing the direct URL. Downloads are available only when you choose Download.";
    }

    public async Task ResolveAndPlayAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        ErrorMessage = null;
        CurrentSource = null;
        if (!TryParseSourceUri(Url, out var sourceUri))
        {
            ErrorMessage = "Enter a valid HTTP or HTTPS URL without embedded login credentials.";
            Status = "The link could not be used.";
            return;
        }

        IsBusy = true;
        Status = "Resolving online video…";
        try
        {
            var source = await _mediaService.ResolveAsync(sourceUri);
            if (_disposed)
            {
                return;
            }

            CurrentSource = source;
            Status = "Opening in River’s player…";
            PlaybackRequested?.Invoke(source);
            Status = "Playing online. Downloads are available only when you choose Download.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            Status = "Could not resolve this link.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DownloadAsync()
    {
        if (CurrentSource == null || IsBusy || _disposed)
        {
            return;
        }

        ErrorMessage = null;
        var extension = GetSuggestedExtension(CurrentSource);
        var suggestedName = MakeSafeFileName(CurrentSource.Title, extension);
        IsBusy = true;
        try
        {
            var destinationPath = await _dialogs.PickDownloadDestinationAsync(suggestedName, extension).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                Status = "Download cancelled. No media was saved.";
                return;
            }

            bool replaceExisting = false;
            if (File.Exists(destinationPath))
            {
                replaceExisting = await _dialogs.ConfirmReplaceAsync(destinationPath).ConfigureAwait(true);
                if (!replaceExisting)
                {
                    Status = "Download cancelled. The existing file was left unchanged.";
                    return;
                }
            }

            _downloadCancellation = new CancellationTokenSource();
            OnPropertyChanged(nameof(IsCancelVisible));
            (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
            DownloadProgress = 0;
            IsProgressIndeterminate = true;
            Status = "Downloading…";
            var progress = new Progress<OnlineMediaDownloadProgress>(item =>
            {
                if (_disposed)
                {
                    return;
                }

                if (item.Percent.HasValue)
                {
                    DownloadProgress = item.Percent.Value;
                    IsProgressIndeterminate = false;
                }
                else
                {
                    IsProgressIndeterminate = true;
                }
                if (!string.IsNullOrWhiteSpace(item.Status))
                {
                    Status = item.Status;
                }
            });

            var savedPath = await _downloadManager.DownloadToAsync(
                CurrentSource,
                destinationPath,
                replaceExisting,
                progress,
                _downloadCancellation.Token,
                _dialogs.ConfirmReplaceAsync);
            Status = $"Download saved as {Path.GetFileName(savedPath)}.";
        }
        catch (OperationCanceledException)
        {
            Status = "Download cancelled. Partial media was removed.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            Status = "Download failed.";
        }
        finally
        {
            _downloadCancellation?.Dispose();
            _downloadCancellation = null;
            IsProgressIndeterminate = false;
            IsBusy = false;
            OnPropertyChanged(nameof(IsCancelVisible));
            (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public void CancelDownload()
    {
        try
        {
            _downloadCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The download completed while the cancel action was being dispatched.
        }
    }

    public static bool TryParseSourceUri(string? value, out Uri sourceUri)
    {
        sourceUri = null!;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        sourceUri = parsed;
        return true;
    }

    private static string GetSuggestedExtension(OnlineMediaSource source)
    {
        var format = source.Format?.Trim().TrimStart('.');
        if (format?.Equals("m3u8", StringComparison.OrdinalIgnoreCase) == true ||
            format?.Equals("mpd", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ".mp4";
        }

        if (string.IsNullOrWhiteSpace(format) || format.Length > 8)
        {
            return ".mp4";
        }

        foreach (var character in format)
        {
            if (!char.IsAsciiLetterOrDigit(character))
            {
                return ".mp4";
            }
        }
        return "." + format.ToLowerInvariant();
    }

    private static string MakeSafeFileName(string title, string extension)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeTitle = string.Join("", title.Trim().Select(character =>
            Array.IndexOf(invalidCharacters, character) >= 0 || char.IsControl(character) ? "_" : character.ToString())).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(safeTitle))
        {
            safeTitle = "online-video";
        }

        const int maxTitleLength = 120;
        if (safeTitle.Length > maxTitleLength)
        {
            safeTitle = safeTitle[..maxTitleLength];
        }
        return safeTitle + extension;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _downloadCancellation?.Cancel();
        _downloadCancellation?.Dispose();
        _downloadCancellation = null;
        OnPropertyChanged(nameof(IsCancelVisible));
    }
}
