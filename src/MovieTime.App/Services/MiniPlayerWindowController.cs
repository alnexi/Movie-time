using System;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MovieTime.App.Views;
using MovieTime.App.ViewModels;
using MovieTime.Core.Playback;
using Windows.Graphics;

namespace MovieTime.App.Services;

/// <summary>
/// Presents one playback window's video in a separate Floating Mini Player window and returns it to the
/// original playback window, without touching the playback session.
/// </summary>
/// <remarks>
/// <para>
/// The original playback window stays open, alive and with its own window handle (HWND) throughout.
/// The mini player is a separate small borderless window. Both windows display the same Direct3D11
/// composition swap chain owned by the playback session's <see cref="PlaybackSurface"/>: entering mini
/// mode detaches the original window's SwapChainPanel and attaches the mini window's panel, and
/// restoring does the reverse. LibVLC's video output keeps rendering into that one swap chain, so the
/// same LibVLC instance, the same media and the same output continue: position, play state, speed,
/// volume and tracks are never reset and no media is reopened.
/// </para>
/// <para>
/// All geometry is in device-independent pixels (DIPs); conversion to physical pixels happens only
/// when the mini window is moved or resized, so the mini player is the same apparent size at any DPI.
/// Each playback window owns its own controller, surface and mini window, so independent playback
/// windows never interfere.
/// </para>
/// </remarks>
public sealed class MiniPlayerWindowController : IDisposable
{
    private readonly Window _ownerWindow;
    private readonly SwapChainPanel _ownerPanel;
    private readonly PlaybackSurface _surface;
    private readonly PlayerViewModel _viewModel;
    private readonly Func<bool>? _alwaysOnTopProvider;
    private readonly ILogger? _logger;
    private readonly MiniPlayerPresentation _presentation = new();

    private MiniPlayerWindow? _miniWindow;
    private DisplayChangeHook? _displayChangeHook;
    private MiniPlayerBounds _lastMiniPlayerBounds = MiniPlayerBounds.Empty;
    private double _lastAspectRatio = MiniPlayerLayout.DefaultAspectRatio;
    private bool _isDisposed;

    /// <summary>
    /// Creates the mini player controller for one playback window.
    /// </summary>
    /// <param name="ownerWindow">The original playback window, which stays open while the mini player is active.</param>
    /// <param name="ownerPanel">The original playback window's video panel, to which the video returns on restore.</param>
    /// <param name="surface">The playback session's surface that owns the video's swap chain.</param>
    /// <param name="viewModel">The playback session's view model, shared with the mini player's HUD.</param>
    /// <param name="alwaysOnTopProvider">
    /// Supplies the current always-on-top preference. It is read when mini mode is entered and whenever
    /// it is re-applied, so a setting changed in Settings takes effect without leaving mini mode.
    /// </param>
    /// <param name="logger">Optional logger for best-effort window failures.</param>
    public MiniPlayerWindowController(
        Window ownerWindow,
        SwapChainPanel ownerPanel,
        PlaybackSurface surface,
        PlayerViewModel viewModel,
        Func<bool>? alwaysOnTopProvider = null,
        ILogger? logger = null)
    {
        _ownerWindow = ownerWindow ?? throw new ArgumentNullException(nameof(ownerWindow));
        _ownerPanel = ownerPanel ?? throw new ArgumentNullException(nameof(ownerPanel));
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _alwaysOnTopProvider = alwaysOnTopProvider;
        _logger = logger;
    }

    /// <summary>True while this playback window's video is presented in its floating mini player.</summary>
    public bool IsActive => _presentation.IsMiniPlayerActive;

    /// <summary>
    /// Raised after the mini player is shown or after the video has returned to the original window,
    /// so the owning window can restore focus and cursor state.
    /// </summary>
    public event Action<bool>? StateChanged;

    /// <summary>The monitor work area holding the mini player, in DIPs, or empty when not showing.</summary>
    public MiniPlayerBounds CurrentWorkArea => _miniWindow?.CurrentWorkArea ?? MiniPlayerBounds.Empty;

    /// <summary>The bounds the mini player currently occupies, in DIPs, or empty when not showing.</summary>
    public MiniPlayerBounds CurrentBounds
    {
        get
        {
            var mini = _miniWindow;
            if (mini == null)
            {
                return MiniPlayerBounds.Empty;
            }

            var bounds = mini.CurrentBounds;
            return bounds.IsEmpty ? mini.LastKnownBounds : bounds;
        }
    }

    /// <summary>
    /// Enters mini player mode: creates the separate mini player window at the compact default (or
    /// the position and size the user last chose in this session), shows it, and attaches the
    /// session's existing swap chain to its panel. The original playback window is untouched: it stays
    /// open, keeps its window handle, and shows its transfer message through the view model's
    /// <see cref="PlayerViewModel.IsMiniPlayerActive"/> state. Playback is never restarted.
    /// Returns false when the mini player could not be shown, leaving the normal player as it was.
    /// </summary>
    public bool Enter(double aspectRatio)
    {
        if (_isDisposed || !_presentation.CanEnter)
        {
            return false;
        }

        try
        {
            var workArea = GetWorkArea(_ownerWindow);
            var aspect = MiniPlayerLayout.SanitizeAspectRatio(aspectRatio);
            var target = MiniPlayerLayout.RestoreOrDefault(_lastMiniPlayerBounds, workArea, aspect);
            if (target.IsEmpty)
            {
                return false;
            }

            var alwaysOnTop = _alwaysOnTopProvider?.Invoke() ?? true;
            var mini = new MiniPlayerWindow(_viewModel, this);
            try
            {
                mini.Prepare(target, aspect, alwaysOnTop, GetDpiScale(_ownerWindow));
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to prepare the mini player window; staying in the normal player.");
                try { mini.Close(); } catch { }
                return false;
            }

            mini.RestoreRequested += OnMiniRestoreRequested;
            mini.Closed += OnMiniWindowClosed;
            _miniWindow = mini;

            if (!_presentation.MarkEntered())
            {
                _miniWindow = null;
                CloseMiniWindow(mini, alreadyClosed: false);
                return false;
            }

            _lastAspectRatio = aspect;
            _lastMiniPlayerBounds = target;

            try
            {
                // Show the mini window, then hand the session's existing swap chain to its panel:
                // binding the mini panel detaches the original window's panel and attaches this one,
                // so the same LibVLC video output now renders inside the mini window. The original
                // playback window stays open and alive with the same handle.
                mini.Activate();
                if (!_surface.Bind(mini.VideoSurface))
                {
                    throw new InvalidOperationException("The playback surface could not be bound to the mini player.");
                }

                // Watch for display changes only while floating, so a removed monitor or a resolution
                // change pulls the mini player back onto a usable screen immediately.
                _displayChangeHook = TryCreateDisplayChangeHook(mini);

                // The view model records the presentation only after the mini window exists and is
                // displaying the video; the original window shows its transfer message from this state.
                _viewModel.ApplyMiniPlayerState(true);
                _viewModel.TriggerInteraction();
                StateChanged?.Invoke(true);

                _logger?.LogInformation(
                    "[MiniPlayer] Entered mini player mode in a separate window ({Width}x{Height}); the original playback window stays open.",
                    target.Width,
                    target.Height);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to show the mini player window; restoring the normal player.");
                RollBackEnter(mini);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to enter mini player mode; staying in the normal player.");
            return false;
        }
    }

    /// <summary>
    /// Leaves mini player mode. When the original playback window is still open, the same swap chain is
    /// attached back to its panel, the mini window closes and the original window is activated (it is
    /// the same window, not a new one). When the original window is closing or gone, only the mini
    /// window is closed and playback ends with the owner.
    /// </summary>
    public bool Exit(MiniPlayerExitReason reason = MiniPlayerExitReason.RestoreRequested)
    {
        if (_isDisposed)
        {
            return false;
        }

        var outcome = _presentation.DecideExit(reason);
        if (outcome == MiniPlayerExitOutcome.None)
        {
            return false;
        }

        var mini = _miniWindow;
        _miniWindow = null;

        if (mini != null)
        {
            RememberBounds(mini);
        }

        DisposeDisplayChangeHook();

        if (outcome == MiniPlayerExitOutcome.RestoreToOwner)
        {
            // The original window is still open, with the same handle and the same panel, so the same
            // swap chain is attached back to it: the video returns to the original window.
            _surface.Bind(_ownerPanel);
        }
        else if (mini != null)
        {
            // The original window is going away, so the mini panel is detached before the mini
            // window closes; the playback surface is released with the playback session.
            try
            {
                _surface.Unbind(mini.VideoSurface);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Could not detach the playback surface from the mini player window.");
            }
        }

        CloseMiniWindow(mini, alreadyClosed: reason == MiniPlayerExitReason.MiniPlayerClosed);

        _viewModel.ApplyMiniPlayerState(false);
        _viewModel.TriggerInteraction();

        if (outcome == MiniPlayerExitOutcome.RestoreToOwner)
        {
            try
            {
                _ownerWindow.Activate();
            }
            catch
            {
                // Activation is a courtesy; the original window is still open and visible.
            }
        }

        StateChanged?.Invoke(false);
        _logger?.LogInformation(
            outcome == MiniPlayerExitOutcome.RestoreToOwner
                ? "[MiniPlayer] Restored the video to the original playback window."
                : "[MiniPlayer] Closed the mini player window with the original playback window.");
        return true;
    }

    /// <summary>
    /// Called when the original playback window is closing (or the application is shutting down): the
    /// mini window is closed safely without trying to return the video to a window that is going away,
    /// and a later close of the mini player stops playback instead of restoring it.
    /// </summary>
    public void OwnerClosing()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_presentation.IsMiniPlayerActive)
        {
            Exit(MiniPlayerExitReason.OwnerClosing);
        }

        _presentation.MarkOwnerClosed();
        DisposeDisplayChangeHook();
    }

    /// <summary>
    /// Re-applies the always-on-top preference to a floating mini player. Does nothing when mini mode
    /// is not active, so the normal player is never kept on top.
    /// </summary>
    public void ApplyAlwaysOnTop(bool alwaysOnTop)
    {
        if (_isDisposed || !_presentation.IsMiniPlayerActive)
        {
            return;
        }

        _miniWindow?.ApplyAlwaysOnTop(alwaysOnTop);
    }

    /// <summary>
    /// Applies a resize drag from one window edge, preserving the video's aspect ratio and respecting
    /// the mini player's minimum and maximum sizes. The deltas are in physical pixels, as the pointer
    /// reports them, and are converted to the DIPs the layout limits use. Returns the applied bounds.
    /// </summary>
    public MiniPlayerBounds Resize(
        MiniPlayerBounds startBounds,
        MiniPlayerResizeEdge edge,
        double widthDelta,
        double heightDelta,
        double aspectRatio)
    {
        var mini = _miniWindow;
        if (_isDisposed || !_presentation.IsMiniPlayerActive || mini == null || startBounds.IsEmpty)
        {
            return startBounds;
        }

        var scale = mini.GetDpiScale();
        var resized = MiniPlayerLayout.ApplyResize(
            startBounds,
            edge,
            (int)Math.Round(widthDelta / scale),
            (int)Math.Round(heightDelta / scale),
            aspectRatio);
        var clamped = MiniPlayerLayout.ClampToWorkArea(resized, mini.CurrentWorkArea);
        mini.ApplyBounds(clamped);
        _lastMiniPlayerBounds = clamped;
        return clamped;
    }

    /// <summary>
    /// Handles a display change (a resolution change, or a monitor being added, removed or rearranged)
    /// by pulling the floating mini player back onto an available screen.
    /// </summary>
    public void HandleDisplayChanged(double aspectRatio)
    {
        if (_isDisposed || !_presentation.IsMiniPlayerActive)
        {
            return;
        }

        _lastAspectRatio = MiniPlayerLayout.SanitizeAspectRatio(aspectRatio);
        HandleDisplayChangedCore();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            OwnerClosing();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to close the mini player while disposing its controller.");
        }

        _isDisposed = true;
        DisposeDisplayChangeHook();
    }

    // ================= INTERNAL =================

    private void RollBackEnter(MiniPlayerWindow mini)
    {
        _presentation.DecideExit(MiniPlayerExitReason.RestoreRequested);
        _miniWindow = null;
        DisposeDisplayChangeHook();

        try
        {
            _surface.Bind(_ownerPanel);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not return the playback surface after a failed mini player start.");
        }

        CloseMiniWindow(mini, alreadyClosed: false);
        _viewModel.ApplyMiniPlayerState(false);
        StateChanged?.Invoke(false);
    }

    private void OnMiniRestoreRequested()
    {
        Exit(MiniPlayerExitReason.RestoreRequested);
    }

    /// <summary>
    /// The user closed the mini window itself (Alt+F4 or the taskbar). The video returns to the
    /// original window, exactly like the Restore action, while that window is still open.
    /// </summary>
    private void OnMiniWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isDisposed || !ReferenceEquals(sender, _miniWindow))
        {
            return;
        }

        Exit(MiniPlayerExitReason.MiniPlayerClosed);
    }

    private void CloseMiniWindow(MiniPlayerWindow? mini, bool alreadyClosed)
    {
        if (mini == null)
        {
            return;
        }

        mini.RestoreRequested -= OnMiniRestoreRequested;
        mini.Closed -= OnMiniWindowClosed;

        if (alreadyClosed)
        {
            return;
        }

        try
        {
            mini.Close();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not close the mini player window.");
        }
    }

    private void RememberBounds(MiniPlayerWindow mini)
    {
        try
        {
            var bounds = mini.LastKnownBounds;
            if (bounds.IsEmpty)
            {
                bounds = mini.CurrentBounds;
            }

            if (!bounds.IsEmpty)
            {
                _lastMiniPlayerBounds = bounds;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not remember the mini player's last bounds.");
        }
    }

    private void HandleDisplayChangedCore()
    {
        if (_isDisposed || !_presentation.IsMiniPlayerActive)
        {
            return;
        }

        try
        {
            var mini = _miniWindow;
            if (mini == null)
            {
                return;
            }

            var workArea = mini.CurrentWorkArea;
            if (workArea.IsEmpty)
            {
                return;
            }

            var current = mini.CurrentBounds;
            if (current.IsEmpty)
            {
                current = _lastMiniPlayerBounds;
            }

            if (current.IsEmpty)
            {
                return;
            }

            var restored = MiniPlayerLayout.RestoreOrDefault(current, workArea, _lastAspectRatio);
            if (!restored.IsEmpty)
            {
                mini.ApplyBounds(restored);
                _lastMiniPlayerBounds = restored;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not re-place the mini player after a display change.");
        }
    }

    private DisplayChangeHook? TryCreateDisplayChangeHook(MiniPlayerWindow mini)
    {
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(mini);
            return handle == IntPtr.Zero ? null : new DisplayChangeHook(handle, HandleDisplayChangedCore, _logger);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not watch for display changes for the mini player.");
            return null;
        }
    }

    private void DisposeDisplayChangeHook()
    {
        _displayChangeHook?.Dispose();
        _displayChangeHook = null;
    }

    // ================= DPI AND WORK AREA =================

    /// <summary>
    /// Returns the work area of the display holding <paramref name="window"/>, in DIPs.
    /// </summary>
    public static MiniPlayerBounds GetWorkArea(Window window)
    {
        try
        {
            var appWindow = window.AppWindow;
            var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea != null)
            {
                var scale = GetDpiScale(window);
                var workArea = displayArea.WorkArea;
                return new MiniPlayerBounds(
                    (int)Math.Round(workArea.X / scale),
                    (int)Math.Round(workArea.Y / scale),
                    (int)Math.Round(workArea.Width / scale),
                    (int)Math.Round(workArea.Height / scale));
            }
        }
        catch
        {
            // Falls through to an unknown work area.
        }

        return MiniPlayerBounds.Empty;
    }

    /// <summary>
    /// Physical pixels per DIP for this window's monitor. Re-read on every use, because dragging the
    /// mini player to another monitor changes it.
    /// </summary>
    private static double GetDpiScale(Window window)
    {
        try
        {
            var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
            if (dpi > 0)
            {
                var scale = dpi / 96.0;
                if (double.IsFinite(scale) && scale >= 0.5 && scale <= 4.0)
                {
                    return scale;
                }
            }
        }
        catch
        {
            // Falls back to 100%.
        }

        return 1.0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr windowHandle);
}
