using System;
using System.Windows.Input;
using MovieTime.App.Common;
using MovieTime.Core.Updates;

namespace MovieTime.App.ViewModels;

/// <summary>
/// ViewModel driving River's non-intrusive Liquid Glass update notification banner.
/// Automatically suppresses visibility during media playback or while viewing Settings -> Software Updates.
/// </summary>
public sealed class UpdateNotificationViewModel : ObservableObject, IDisposable
{
    private readonly IUpdateService _updateService;
    private readonly IDispatcherService? _dispatcher;

    private UpdateStateSnapshot _snapshot;
    private bool _isPlayerActive;
    private bool _isOnUpdatesTab;
    private bool _disposed;

    public event Action? UpdateNowRequested;

    public bool IsPlayerActive
    {
        get => _isPlayerActive;
        set
        {
            if (SetProperty(ref _isPlayerActive, value))
            {
                OnPropertyChanged(nameof(IsVisible));
            }
        }
    }

    public bool IsOnUpdatesTab
    {
        get => _isOnUpdatesTab;
        set
        {
            if (SetProperty(ref _isOnUpdatesTab, value))
            {
                OnPropertyChanged(nameof(IsVisible));
            }
        }
    }

    public bool IsVisible =>
        _snapshot.IsNotificationVisible &&
        _snapshot.AvailableRelease != null &&
        !IsPlayerActive &&
        !IsOnUpdatesTab;

    public bool IsAlreadyDownloaded => _snapshot.IsDownloadedAndVerified;

    public string TitleText => IsAlreadyDownloaded
        ? $"River v{NewVersionText} Ready to Install"
        : $"River v{NewVersionText} Available";

    public string NewVersionText => _snapshot.AvailableRelease?.Version.NormalizedVersion ?? string.Empty;

    public string VersionComparisonText =>
        $"Installed v{_snapshot.CurrentVersion}  \u2192  New v{NewVersionText}";

    public string ReleaseMetaText
    {
        get
        {
            var rel = _snapshot.AvailableRelease;
            if (rel == null) return string.Empty;
            var dateStr = rel.PublishedAtUtc.ToLocalTime().ToString("MMM d, yyyy");
            var sizeStr = rel.InstallerSizeBytes > 0
                ? ReleaseNotesFormatter.FormatBytes(rel.InstallerSizeBytes)
                : "Size unavailable";
            return $"Released {dateStr}  \u2022  {sizeStr}";
        }
    }

    public string DownloadStatusBadgeText => IsAlreadyDownloaded
        ? "Downloaded & Verified"
        : "Not Downloaded Yet";

    public string ReleaseNotesText =>
        ReleaseNotesFormatter.FormatForDisplay(_snapshot.AvailableRelease?.ReleaseNotes);

    public string PrimaryButtonText => IsAlreadyDownloaded ? "Install Update" : "Update Now";

    public ICommand UpdateNowCommand { get; }
    public ICommand LaterCommand { get; }
    public ICommand SkipVersionCommand { get; }

    public UpdateNotificationViewModel(
        IUpdateService updateService,
        IDispatcherService? dispatcher = null)
    {
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _dispatcher = dispatcher;
        _snapshot = _updateService.CurrentState;

        UpdateNowCommand = new RelayCommand(() =>
        {
            _updateService.DismissNotification();
            UpdateNowRequested?.Invoke();
        });

        LaterCommand = new RelayCommand(() => _updateService.DismissNotification());

        SkipVersionCommand = new AsyncRelayCommand(async () =>
        {
            await _updateService.SkipAvailableVersionAsync();
        });

        _updateService.StateChanged += OnUpdateStateChanged;
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snapshot)
    {
        void Apply()
        {
            _snapshot = snapshot;
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(IsAlreadyDownloaded));
            OnPropertyChanged(nameof(TitleText));
            OnPropertyChanged(nameof(NewVersionText));
            OnPropertyChanged(nameof(VersionComparisonText));
            OnPropertyChanged(nameof(ReleaseMetaText));
            OnPropertyChanged(nameof(DownloadStatusBadgeText));
            OnPropertyChanged(nameof(ReleaseNotesText));
            OnPropertyChanged(nameof(PrimaryButtonText));
        }

        if (_dispatcher != null)
        {
            _dispatcher.RunOnUi(Apply);
        }
        else
        {
            Apply();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _updateService.StateChanged -= OnUpdateStateChanged;
    }
}
