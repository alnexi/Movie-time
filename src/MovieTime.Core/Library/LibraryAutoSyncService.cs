using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Library.Models;

namespace MovieTime.Core.Library;

/// <summary>
/// Hybrid filesystem auto-synchronization service.
/// Combines debounced real-time System.IO.FileSystemWatcher monitoring with periodic
/// background reconciliation to guarantee that Movie Time / River's library accurately
/// mirrors the actual filesystem state across all active MLibrary drives.
/// </summary>
public sealed class LibraryAutoSyncService : ILibraryAutoSyncService
{
    private const int DefaultDebounceMilliseconds = 2000;
    private const int DefaultReconciliationSeconds = 900;
    private const int DefaultAvailabilityCheckSeconds = 60;
    private const int WatcherBufferSize = 65536; // 64 KB buffer for high event loads

    private readonly IScanRootService _scanRootService;
    private readonly ILibraryImportService _importService;
    private readonly ILogger<LibraryAutoSyncService> _logger;

    private readonly Dictionary<int, FileSystemWatcher> _watchers = new();
    private readonly HashSet<int> _offlineRootIds = new();
    private readonly object _watcherLock = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    private Timer? _debounceTimer;
    private Timer? _periodicTimer;
    private CancellationTokenSource? _cts;

    private int _reconciliationIntervalSeconds = DefaultReconciliationSeconds;
    private long _lastFullScanTimestamp;
    private volatile bool _fullScanPending;
    private bool _isRunning;
    private bool _isDisposed;

    public bool IsRunning => _isRunning && !_isDisposed;

    public int ReconciliationIntervalSeconds
    {
        get => _reconciliationIntervalSeconds;
        set
        {
            _reconciliationIntervalSeconds = Math.Max(5, value);

            // Keep the check cadence able to honour a deliberately short reconciliation interval
            var checkInterval = CurrentCheckIntervalSeconds;
            if (_isRunning && _periodicTimer != null)
            {
                try
                {
                    var interval = TimeSpan.FromSeconds(checkInterval);
                    _periodicTimer.Change(interval, interval);
                }
                catch (ObjectDisposedException)
                {
                    // Shutdown race
                }
            }

            _logger.LogInformation("Full reconciliation interval updated to {IntervalSeconds} seconds (check every {CheckSeconds}s).",
                _reconciliationIntervalSeconds, checkInterval);
        }
    }

    private int CurrentCheckIntervalSeconds => Math.Min(DefaultAvailabilityCheckSeconds, _reconciliationIntervalSeconds);

    public event EventHandler<LibraryImportResult>? SyncCompleted;

    public LibraryAutoSyncService(
        IScanRootService scanRootService,
        ILibraryImportService importService,
        ILogger<LibraryAutoSyncService>? logger = null)
    {
        _scanRootService = scanRootService ?? throw new ArgumentNullException(nameof(scanRootService));
        _importService = importService ?? throw new ArgumentNullException(nameof(importService));
        _logger = logger ?? NullLogger<LibraryAutoSyncService>.Instance;

        // Relay ImportCompleted events from the underlying import service
        _importService.ImportCompleted += (s, e) =>
        {
            SyncCompleted?.Invoke(this, e);
        };
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_watcherLock)
        {
            if (_isRunning || _isDisposed)
            {
                return;
            }

            _isRunning = true;
            _cts = new CancellationTokenSource();
        }

        _logger.LogInformation("Starting LibraryAutoSyncService (Reconciliation: {ReconSeconds}s, Debounce: {DebounceMs}ms)...",
            _reconciliationIntervalSeconds, DefaultDebounceMilliseconds);

        // 1. Initialize FileSystemWatchers for all currently enabled scan roots
        await RefreshWatchersAsync().ConfigureAwait(false);

        // 2. Set up the debounced synchronization timer (one-shot, armed on events)
        _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);

        // 3. Schedule the first full reconciliation shortly after startup so files added while River was
        //    closed appear promptly, then rely on the periodic availability check below.
        _fullScanPending = true;

        // 4. Set up the cheap periodic availability check. It only queries scan roots and verifies that
        //    each root's drive is reachable, and it starts a full reconciliation only when one is due.
        var checkInterval = TimeSpan.FromSeconds(CurrentCheckIntervalSeconds);
        _periodicTimer = new Timer(OnPeriodicTimerElapsed, null, checkInterval, checkInterval);

        _logger.LogInformation("LibraryAutoSyncService started successfully with {WatcherCount} active watcher(s).", _watchers.Count);
    }

    public Task StopAsync()
    {
        lock (_watcherLock)
        {
            if (!_isRunning)
            {
                return Task.CompletedTask;
            }

            _isRunning = false;
            _cts?.Cancel();

            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _periodicTimer?.Change(Timeout.Infinite, Timeout.Infinite);

            DisposeAllWatchers();
        }

        _logger.LogInformation("LibraryAutoSyncService stopped.");
        return Task.CompletedTask;
    }

    public async Task RefreshWatchersAsync()
    {
        if (_isDisposed) return;

        try
        {
            var roots = await _scanRootService.GetRootsAsync(_cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            var enabledRoots = roots.Where(r => r.IsEnabled).ToList();

            lock (_watcherLock)
            {
                var currentIds = new HashSet<int>(enabledRoots.Select(r => r.Id));

                // 1. Forget availability tracking for roots that were disabled or deleted
                _offlineRootIds.RemoveWhere(id => !currentIds.Contains(id));

                // 2. Remove watchers for roots that were disabled or deleted
                var toRemove = _watchers.Keys.Where(id => !currentIds.Contains(id)).ToList();
                foreach (var id in toRemove)
                {
                    if (_watchers.TryGetValue(id, out var watcher))
                    {
                        TeardownWatcher(watcher);
                        _watchers.Remove(id);
                        _logger.LogInformation("Removed FileSystemWatcher for scan root {Id}.", id);
                    }
                }

                // 3. Add or verify watchers for currently enabled roots
                foreach (var root in enabledRoots)
                {
                    // Verify physical drive accessibility (Drive Safety check)
                    var driveRoot = Path.GetPathRoot(root.Path);
                    bool isDriveReady = true;
                    if (!string.IsNullOrEmpty(driveRoot))
                    {
                        try
                        {
                            var dInfo = new DriveInfo(driveRoot);
                            isDriveReady = dInfo.IsReady;
                        }
                        catch
                        {
                            // In case drive property query fails, fall back to Directory.Exists
                        }
                    }

                    if (!isDriveReady || !Directory.Exists(root.Path))
                    {
                        // Remember that this root was unavailable so that its return can be detected below
                        _offlineRootIds.Add(root.Id);

                        // If drive disconnected or folder missing, remove existing watcher if present
                        if (_watchers.TryGetValue(root.Id, out var staleWatcher))
                        {
                            TeardownWatcher(staleWatcher);
                            _watchers.Remove(root.Id);
                            _logger.LogWarning("Scan root '{Path}' is offline. Suspended watcher without modifying records.", root.Path);
                        }
                        continue;
                    }

                    // A root that was offline is reachable again. Its watcher could not observe the changes
                    // made while it was disconnected, so a full reconciliation is required.
                    if (_offlineRootIds.Remove(root.Id))
                    {
                        _fullScanPending = true;
                        _logger.LogInformation("Scan root '{Path}' is available again. Scheduling a full library reconciliation.", root.Path);
                    }

                    // Create watcher if not already registered
                    if (!_watchers.ContainsKey(root.Id))
                    {
                        try
                        {
                            var watcher = new FileSystemWatcher(root.Path)
                            {
                                IncludeSubdirectories = true,
                                InternalBufferSize = WatcherBufferSize,
                                NotifyFilter = NotifyFilters.FileName |
                                               NotifyFilters.DirectoryName |
                                               NotifyFilters.LastWrite |
                                               NotifyFilters.Size
                            };

                            watcher.Created += OnFileSystemEvent;
                            watcher.Deleted += OnFileSystemEvent;
                            watcher.Changed += OnFileSystemEvent;
                            watcher.Renamed += OnFileSystemRenamed;
                            watcher.Error += OnWatcherError;

                            watcher.EnableRaisingEvents = true;
                            _watchers[root.Id] = watcher;
                            _logger.LogInformation("Active FileSystemWatcher attached to '{Path}' (RootId: {Id}).", root.Path, root.Id);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to initialize FileSystemWatcher for root '{Path}'.", root.Path);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing scan root watchers.");
        }
    }

    public Task TriggerSyncAsync()
    {
        ArmDebounceTimer();
        return Task.CompletedTask;
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (ShouldProcessEvent(e.FullPath))
        {
            _logger.LogDebug("Filesystem event [{ChangeType}] detected: '{FullPath}'. Arming debounce timer.", e.ChangeType, e.FullPath);
            ArmDebounceTimer();
        }
    }

    private void OnFileSystemRenamed(object sender, RenamedEventArgs e)
    {
        if (ShouldProcessEvent(e.FullPath) || ShouldProcessEvent(e.OldFullPath))
        {
            _logger.LogDebug("Filesystem rename detected: '{OldPath}' -> '{NewPath}'. Arming debounce timer.", e.OldFullPath, e.FullPath);
            ArmDebounceTimer();
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        _logger.LogWarning(ex, "FileSystemWatcher encountered a buffer overflow or operating system error. Scheduling recovery reconciliation.");
        _fullScanPending = true;
        ArmDebounceTimer();
    }

    private static bool ShouldProcessEvent(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        // If it's a directory (or directory event where no extension exists)
        if (Directory.Exists(path)) return true;

        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            // Might be a directory being renamed/created/deleted
            return true;
        }

        // Process if the extension matches one of River's supported video types
        return AppConstants.SupportedVideoExtensions.Contains(ext);
    }

    private void ArmDebounceTimer()
    {
        if (_isDisposed || !_isRunning) return;

        try
        {
            // Reset debounce countdown: wait for file writes/copies to settle
            _debounceTimer?.Change(DefaultDebounceMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown race
        }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        _ = ExecuteSyncAsync("Debounced Filesystem Watcher");
    }

    private void OnPeriodicTimerElapsed(object? state)
    {
        _ = RunPeriodicCycleAsync();
    }

    private async Task RunPeriodicCycleAsync()
    {
        if (_isDisposed || !_isRunning) return;

        // 1. Cheap availability check: re-check drive availability and register or restore watchers.
        //    This only reads the registered scan roots and does not enumerate media files.
        await RefreshWatchersAsync().ConfigureAwait(false);

        // 2. Full reconciliation runs only when it is needed: after startup, when an offline root returns,
        //    after a watcher error, or when the safety interval has elapsed. Otherwise the cycle stops here.
        var safetyInterval = TimeSpan.FromSeconds(_reconciliationIntervalSeconds);
        var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastFullScanTimestamp));
        if (!_fullScanPending && elapsed < safetyInterval)
        {
            return;
        }

        var ran = await ExecuteSyncAsync("Periodic Reconciliation").ConfigureAwait(false);
        if (!ran)
        {
            // The scan was skipped (another sync is running or the import is busy); retry on the next cycle
            _fullScanPending = true;
        }
    }

    /// <summary>
    /// Runs one library import. Returns true when an import was attempted, false when it was skipped.
    /// </summary>
    private async Task<bool> ExecuteSyncAsync(string triggerSource)
    {
        if (_isDisposed || !_isRunning) return false;

        // Non-blocking concurrency gate: if a scan is already running, avoid stacking duplicate scans
        if (!await _syncGate.WaitAsync(0).ConfigureAwait(false))
        {
            _logger.LogDebug("Auto-sync requested via [{Trigger}], but a synchronization operation is already in flight. Skipping duplicate trigger.", triggerSource);
            return false;
        }

        try
        {
            if (_importService.IsImporting)
            {
                _logger.LogDebug("Underlying ILibraryImportService is already executing. Bypassing auto-sync.");
                return false;
            }

            _logger.LogInformation("Executing automated library synchronization. Trigger: [{Trigger}]...", triggerSource);

            // A full import starting now covers every pending reason (startup, root returned, watcher error)
            _fullScanPending = false;

            var options = new LibraryImportOptions
            {
                ForceReparse = false
            };

            var result = await _importService.ImportAsync(options, null, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _lastFullScanTimestamp, Stopwatch.GetTimestamp());

            _logger.LogInformation("Automated library synchronization completed cleanly via [{Trigger}]. Imported: {Imported}, Updated: {Updated}, Missing: {Missing}, Unchanged: {Unchanged}.",
                triggerSource, result.FilesImported, result.FilesUpdated, result.FilesMissing, result.FilesUnchanged);
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Automated library synchronization was cancelled.");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            // Another import acquired the import lock after the IsImporting check; keep the pending work for the next cycle
            _logger.LogDebug(ex, "Automated library synchronization deferred because an import is already running.");
            return false;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastFullScanTimestamp, Stopwatch.GetTimestamp());
            _logger.LogError(ex, "Automated library synchronization encountered an error.");
            return true;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private void TeardownWatcher(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileSystemEvent;
            watcher.Deleted -= OnFileSystemEvent;
            watcher.Changed -= OnFileSystemEvent;
            watcher.Renamed -= OnFileSystemRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error tearing down FileSystemWatcher.");
        }
    }

    private void DisposeAllWatchers()
    {
        foreach (var watcher in _watchers.Values)
        {
            TeardownWatcher(watcher);
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _isRunning = false;

        _cts?.Cancel();
        _cts?.Dispose();

        _debounceTimer?.Dispose();
        _periodicTimer?.Dispose();

        DisposeAllWatchers();
        _syncGate.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
