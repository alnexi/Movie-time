using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using MovieTime.App.Common;
using MovieTime.Core.Streaming;

namespace MovieTime.App.ViewModels;

public sealed class OnlineStreamingViewModel : ObservableObject, IDisposable
{
    private readonly IOnlineMediaService _discovery;
    private readonly IOnlineMediaDownloadManager _downloads;
    private readonly IOnlineStreamingDialogService _dialogs;
    private CancellationTokenSource? _operation;
    private string _url = string.Empty;
    private string _status = "Paste a public video or website link to begin.";
    private string? _error;
    private OnlineMediaSource? _source;
    private bool _downloading;
    private bool _disposed;
    private bool _indeterminate;
    private double _progress;

    public event Action<OnlineMediaSource>? PlaybackRequested;
    public event Action<string>? NavigationRequested;

    public string Url
    {
        get => _url;
        set
        {
            if (!SetProperty(ref _url, value)) return;
            if (!_downloading) CancelOperation();
            SetSource(null);
            SetError(null);
            CommandsChanged();
        }
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string? ErrorMessage => _error;
    public bool HasError => _error != null;
    public OnlineMediaSource? CurrentSource => _source;
    public bool HasCurrentSource => _source != null;
    public bool IsBusy => _operation != null;
    public bool CanResolve => !_disposed && !IsBusy;
    public bool CanPlay => CanResolve && HasCurrentSource;
    public bool CanDownload => CanResolve && _source?.CanDownload == true;
    public bool CanOpenWebsite => CanResolve && TryParseSourceUri(Url, out var uri) && uri.Scheme == "https";
    public bool IsCancelVisible => IsBusy;
    public bool IsDownloading => _downloading;
    public string SourceTitle => _source?.Title ?? string.Empty;
    public string SourceDetails => _source is { } source
        ? $"{source.Provider}  ·  {source.Format?.ToUpperInvariant() ?? "Video"}  ·  {(source.Kind == OnlineMediaKind.Progressive ? source.SelectedHeight is int h ? $"{h}p selected" : "Native playback" : "Auto quality (LibVLC)")}"
        : string.Empty;
    public string SourceQualities => _source is { Qualities.Count: > 0 } source
        ? "Reported qualities: " + string.Join(", ", source.Qualities.Select(q => q.Label).Distinct().Take(8))
        : string.Empty;
    public string DownloadAvailability => _source?.DownloadCapability switch
    {
        OnlineDownloadCapability.ProgressiveFile => "Saves the original file. Save it only if you have permission.",
        OnlineDownloadCapability.ExtractedMedia => "Saves a copy through the verified extractor. Save it only if you have permission.",
        _ => "Saving is unavailable for this source."
    };
    public double DownloadProgress { get => _progress; private set => SetProperty(ref _progress, Math.Clamp(value, 0, 100)); }
    public bool IsProgressIndeterminate { get => _indeterminate; private set => SetProperty(ref _indeterminate, value); }

    public ICommand BackToHomeCommand { get; }
    public ICommand DiscoverCommand { get; }
    public ICommand PlayOnlineCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand OpenWebsiteCommand { get; }

    public OnlineStreamingViewModel(IOnlineMediaService discovery, IOnlineMediaDownloadManager downloads, IOnlineStreamingDialogService dialogs)
    {
        _discovery = discovery;
        _downloads = downloads;
        _dialogs = dialogs;
        BackToHomeCommand = new RelayCommand(() => { CancelOperation(); NavigationRequested?.Invoke("Home"); });
        DiscoverCommand = new AsyncRelayCommand(() => DiscoverAsync(false), () => CanResolve);
        PlayOnlineCommand = new AsyncRelayCommand(ResolveAndPlayAsync, () => CanPlay);
        DownloadCommand = new AsyncRelayCommand(DownloadAsync, () => CanDownload);
        CancelDownloadCommand = new RelayCommand(CancelOperation, () => IsBusy);
        OpenWebsiteCommand = new AsyncRelayCommand(OpenWebsiteAsync, () => CanOpenWebsite);
    }

    public async Task ResolveAndPlayAsync()
    {
        if (CanPlay && _source is { IsDirectSource: true } direct)
        {
            try { Status = "Opening River’s player…"; PlaybackRequested?.Invoke(direct); }
            catch (Exception) { Fail(OnlineStreamError.Playback); }
            return;
        }
        // Re-resolve website/CDN URLs on Play; do not cache expiring URLs across opens.
        await DiscoverAsync(true);
    }

    public async Task DiscoverAsync(bool play = false)
    {
        if (!CanResolve) return;
        SetError(null);
        SetSource(null);
        if (!TryParseSourceUri(Url, out var uri))
        {
            Fail(OnlineStreamError.InvalidUrl);
            return;
        }
        using var operation = BeginOperation(false);
        try
        {
            Status = "Discovering video…";
            var result = await _discovery.ResolveAsync(uri, operation.Token);
            if (_disposed || operation.IsCancellationRequested) return;
            SetSource(result);
            Status = play ? "Opening River’s player…" : "Source ready to play.";
            if (play) PlaybackRequested?.Invoke(result);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        { if (!_disposed) Status = "Discovery cancelled."; }
        catch (OnlineStreamException ex) { if (!_disposed && !operation.IsCancellationRequested) Fail(ex.Code); }
        catch (Exception) { if (!_disposed && !operation.IsCancellationRequested) Fail(OnlineStreamError.Extractor); }
        finally { EndOperation(); }
    }

    public async Task DownloadAsync()
    {
        var source = _source;
        if (!CanDownload || source == null) return;
        SetError(null);
        using var operation = BeginOperation(true);
        var token = operation.Token;
        try
        {
            var extension = ".mp4";
            if (_source is { DownloadCapability: OnlineDownloadCapability.ProgressiveFile } direct && direct.Format is { Length: > 0 } format)
            {
                var candidate = "." + format.TrimStart('.').ToLowerInvariant();
                if (candidate.Length <= 9 && candidate.Skip(1).All(char.IsAsciiLetterOrDigit)) extension = candidate;
            }
            var destination = await _dialogs.PickDownloadDestinationAsync(MakeSafeFileName(source.Title, extension), extension);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(destination))
            {
                Status = "Download cancelled. No media was saved.";
                return;
            }
            // Confirm replacement against the final container path, not the name shown in the picker.
            var final = Path.ChangeExtension(destination, extension);
            var replaceExisting = File.Exists(final);
            if (replaceExisting && !await _dialogs.ConfirmReplaceAsync(final))
            {
                Status = "Download cancelled. The existing file was left unchanged.";
                return;
            }
            token.ThrowIfCancellationRequested();
            DownloadProgress = 0;
            IsProgressIndeterminate = true;
            Status = "Downloading…";
            var progress = new Progress<OnlineMediaDownloadProgress>(item =>
            {
                if (_disposed || _operation != operation || token.IsCancellationRequested) return;
                IsProgressIndeterminate = !item.Percent.HasValue;
                if (item.Percent is double percent) DownloadProgress = percent;
                var text = item.Status ?? "Downloading…";
                if (item.BytesPerSecond is double speed && speed > 0) text += $"  ·  {speed / 1024:F0} KiB/s";
                if (item.SecondsRemaining is double seconds && seconds is >= 1 and <= 86400)
                    text += $"  ·  ~{TimeSpan.FromSeconds(seconds):g} remaining";
                Status = text;
            });
            var saved = await _downloads.DownloadToAsync(source, final, replaceExisting, progress, token);
            if (!_disposed) Status = $"Download saved as {Path.GetFileName(saved)}.";
        }
        catch (OperationCanceledException) { if (!_disposed) Status = "Download cancelled. No incomplete video was saved to the destination."; }
        catch (OnlineStreamException ex) { if (!_disposed) Fail(ex.Code, "Download failed."); }
        catch (Exception) { if (!_disposed) Fail(OnlineStreamError.Storage, "Download failed."); }
        finally { EndOperation(); }
    }

    private async Task OpenWebsiteAsync()
    {
        if (!CanOpenWebsite || !TryParseSourceUri(Url, out var uri)) return;
        try
        {
            if (!await _dialogs.OpenWebsiteAsync(uri) && !_disposed) Fail(OnlineStreamError.Unsupported, "Could not open your browser.");
        }
        catch (Exception) { if (!_disposed) Fail(OnlineStreamError.Unsupported, "Could not open your browser."); }
    }

    private CancellationTokenSource BeginOperation(bool download)
    {
        _downloading = download;
        _operation = new CancellationTokenSource();
        CommandsChanged();
        return _operation;
    }

    private void EndOperation()
    {
        _operation = null;
        _downloading = false;
        IsProgressIndeterminate = false;
        if (!_disposed) CommandsChanged();
    }

    private void SetSource(OnlineMediaSource? source)
    {
        _source = source;
        foreach (var property in new[] { nameof(CurrentSource), nameof(HasCurrentSource), nameof(SourceTitle), nameof(SourceDetails), nameof(SourceQualities), nameof(DownloadAvailability) })
            OnPropertyChanged(property);
    }

    private void CommandsChanged()
    {
        foreach (var property in new[] { nameof(IsBusy), nameof(CanResolve), nameof(CanPlay), nameof(CanDownload), nameof(IsCancelVisible), nameof(IsDownloading), nameof(CanOpenWebsite) })
            OnPropertyChanged(property);
        ((AsyncRelayCommand)DiscoverCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)PlayOnlineCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)DownloadCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)OpenWebsiteCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CancelDownloadCommand).RaiseCanExecuteChanged();
    }

    private void SetError(string? error)
    {
        if (SetProperty(ref _error, error, nameof(ErrorMessage))) OnPropertyChanged(nameof(HasError));
    }

    private void Fail(OnlineStreamError code, string status = "The link could not be used.")
    {
        SetError(OnlineStreamException.Describe(code));
        Status = status;
    }

    public void CancelOperation() => _operation?.Cancel();
    public void CancelDownload() => CancelOperation();
    public static bool TryParseSourceUri(string? value, out Uri uri) => OnlineAddressPolicy.TryParse(value, out uri);

    private static string MakeSafeFileName(string title, string extension)
    {
        var name = new string(title.Select(c => "<>:\"/\\|?*".Contains(c) || char.IsControl(c) ? '_' : c).Take(120).ToArray()).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "video";
        return "River - " + name + extension;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelOperation();
        _source = null;
        _url = string.Empty;
    }
}
