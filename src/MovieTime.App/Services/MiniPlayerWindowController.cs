using System;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MovieTime.Core.Playback;
using Windows.Graphics;

namespace MovieTime.App.Services;

/// <summary>
/// Turns one existing playback window into a Floating Mini Player and back, without touching its
/// playback session.
/// </summary>
/// <remarks>
/// <para>
/// The mini player is the playback window itself, resized, made borderless and optionally kept above
/// other windows. That choice is deliberate: River renders video into a WinUI swap chain bound to one
/// window's surface, so presenting the same session in a second window would require either a new
/// engine (a restart, breaking continuity) or moving the swap chain between windows, which cannot be
/// done safely. Resizing the window that already owns the surface keeps the LibVLC instance, the media,
/// the position, the audio output, the selected tracks, the speed and the volume untouched.
/// </para>
/// <para>
/// All geometry in this class is expressed in device-independent pixels (DIPs), which is what
/// <see cref="MiniPlayerLayout"/>'s limits use; the pixel conversion happens only when the window is
/// moved or resized, so the mini player is the same apparent size on a 100% and a 200% display.
/// </para>
/// <para>
/// Each playback window owns its own controller, so entering mini mode in one window never affects
/// another.
/// </para>
/// </remarks>
public sealed class MiniPlayerWindowController : IDisposable
{
    private readonly Window _window;
    private readonly NormalWindowState _normalState = new();
    private readonly Func<bool>? _alwaysOnTopProvider;
    private readonly ILogger? _logger;

    private DisplayChangeHook? _displayChangeHook;
    private double _lastAspectRatio = MiniPlayerLayout.DefaultAspectRatio;
    private bool _isDisposed;
    private bool _isActive;

    /// <summary>
    /// Creates a controller for <paramref name="window"/>.
    /// </summary>
    /// <param name="window">The playback window this controller shrinks and restores.</param>
    /// <param name="alwaysOnTopProvider">
    /// Supplies the current always-on-top preference. It is read when mini mode is entered and whenever
    /// it is re-applied, so a setting changed in Settings takes effect without leaving mini mode.
    /// </param>
    /// <param name="logger">Optional logger for best-effort window failures.</param>
    public MiniPlayerWindowController(
        Window window,
        Func<bool>? alwaysOnTopProvider = null,
        ILogger? logger = null)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _alwaysOnTopProvider = alwaysOnTopProvider;
        _logger = logger;
    }

    /// <summary>True while this window is presented as the floating mini player.</summary>
    public bool IsActive => _isActive;

    /// <summary>
    /// Raised after mini mode is entered or left, so the window can refresh its own chrome (title bar,
    /// cursor hooks) around the transition.
    /// </summary>
    public event Action<bool>? StateChanged;

    private AppWindow? AppWindowOrNull
    {
        get
        {
            try
            {
                return _window.AppWindow;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The monitor work area holding this window, in DIPs. Falls back to the nearest display, and to an
    /// empty area when no display information is available.
    /// </summary>
    public MiniPlayerBounds CurrentWorkArea => GetWorkArea(_window);

    /// <summary>
    /// The bounds the mini player currently occupies, in DIPs, or an empty value when unavailable.
    /// </summary>
    public MiniPlayerBounds CurrentBounds
    {
        get
        {
            var appWindow = AppWindowOrNull;
            if (appWindow == null)
            {
                return MiniPlayerBounds.Empty;
            }

            try
            {
                var scale = GetDpiScale(_window);
                var position = appWindow.Position;
                var size = appWindow.Size;
                return new MiniPlayerBounds(
                    (int)Math.Round(position.X / scale),
                    (int)Math.Round(position.Y / scale),
                    (int)Math.Round(size.Width / scale),
                    (int)Math.Round(size.Height / scale));
            }
            catch
            {
                return MiniPlayerBounds.Empty;
            }
        }
    }

    /// <summary>
    /// Enters mini player mode: remembers the window's normal presentation, then shrinks it, removes its
    /// border and title bar, and applies the always-on-top preference. Playback is untouched.
    /// Returns false when mini mode could not be entered, leaving the window as it was.
    /// </summary>
    public bool Enter(double aspectRatio)
    {
        if (_isDisposed || _isActive)
        {
            return false;
        }

        if (AppWindowOrNull == null)
        {
            return false;
        }

        if (!_normalState.Capture(_window))
        {
            // Without a usable starting state a restore would be surprising, so mini mode is refused.
            return false;
        }

        try
        {
            var workArea = CurrentWorkArea;

            // A position the user chose earlier in this window's session wins, so re-entering mini mode
            // returns the mini player to where they put it; otherwise it starts bottom-right.
            var target = MiniPlayerLayout.RestoreOrDefault(
                _normalState.LastMiniPlayerBounds,
                workArea,
                aspectRatio);

            if (target.IsEmpty)
            {
                return false;
            }

            ApplyFloatingChrome();
            ApplyBounds(target);

            _isActive = true;
            _normalState.LastMiniPlayerBounds = target;
            _lastAspectRatio = MiniPlayerLayout.SanitizeAspectRatio(aspectRatio);

            // Watch for display changes only while floating, so a monitor being removed or a resolution
            // change immediately pulls the window back onto a usable screen.
            _displayChangeHook ??= TryCreateDisplayChangeHook();

            // While floating, the mini player keeps its picture on screen: a minimize (Win+Down or the
            // taskbar menu, which bypasses the disabled minimize button) is undone by restoring the
            // window. Playback is never touched by this.
            AttachAppWindowChanged();

            try
            {
                _window.Activate();
            }
            catch
            {
                // Activation is a courtesy; mini mode is already applied.
            }

            StateChanged?.Invoke(true);
            _logger?.LogInformation("[MiniPlayer] Entered mini player mode.");
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to enter mini player mode; restoring the normal window.");
            RestoreNormalChrome();
            _normalState.Restore(_window);
            return false;
        }
    }

    /// <summary>
    /// Leaves mini player mode and puts the window back exactly as it was: same bounds, same presenter
    /// state, same title bar. Playback continues uninterrupted throughout.
    /// </summary>
    public bool Exit()
    {
        if (_isDisposed || !_isActive)
        {
            return false;
        }

        _isActive = false;
        _displayChangeHook?.Dispose();
        _displayChangeHook = null;
        DetachAppWindowChanged();

        try
        {
            RestoreNormalChrome();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to restore the playback window chrome after the mini player.");
        }

        _normalState.Restore(_window);

        StateChanged?.Invoke(false);
        _logger?.LogInformation("[MiniPlayer] Restored the normal player.");
        return true;
    }

    /// <summary>
    /// Re-applies the always-on-top preference to a floating mini player.
    /// Does nothing when mini mode is not active, so the normal player is never kept on top.
    /// </summary>
    public void ApplyAlwaysOnTop(bool alwaysOnTop)
    {
        if (_isDisposed || !_isActive)
        {
            return;
        }

        try
        {
            if (AppWindowOrNull?.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = alwaysOnTop;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not change the mini player's always-on-top state.");
        }
    }

    /// <summary>
    /// Applies a window drag by a pointer delta in DIPs, keeping the mini player reachable on its
    /// monitor. Returns the applied bounds.
    /// </summary>
    public MiniPlayerBounds Drag(MiniPlayerBounds startBounds, double widthDelta, double heightDelta)
    {
        if (_isDisposed || !_isActive || startBounds.IsEmpty)
        {
            return startBounds;
        }

        var moved = startBounds with
        {
            X = startBounds.X + (int)Math.Round(widthDelta),
            Y = startBounds.Y + (int)Math.Round(heightDelta)
        };

        var clamped = MiniPlayerLayout.ClampToWorkArea(moved, CurrentWorkArea);
        ApplyBounds(clamped);
        _normalState.LastMiniPlayerBounds = clamped;
        return clamped;
    }

    /// <summary>
    /// Applies a resize drag from one window edge, preserving the video's aspect ratio and respecting the
    /// mini player's minimum and maximum sizes. Returns the applied bounds.
    /// </summary>
    public MiniPlayerBounds Resize(
        MiniPlayerBounds startBounds,
        MiniPlayerResizeEdge edge,
        double widthDelta,
        double heightDelta,
        double aspectRatio)
    {
        if (_isDisposed || !_isActive || startBounds.IsEmpty)
        {
            return startBounds;
        }

        var resized = MiniPlayerLayout.ApplyResize(
            startBounds,
            edge,
            (int)Math.Round(widthDelta),
            (int)Math.Round(heightDelta),
            aspectRatio);

        var clamped = MiniPlayerLayout.ClampToWorkArea(resized, CurrentWorkArea);
        ApplyBounds(clamped);
        _normalState.LastMiniPlayerBounds = clamped;
        return clamped;
    }

    /// <summary>
    /// Handles a display change (a resolution change, or a monitor being added, removed or rearranged) by
    /// pulling the floating mini player back onto an available screen.
    /// </summary>
    public void HandleDisplayChanged(double aspectRatio)
    {
        if (_isDisposed || !_isActive)
        {
            return;
        }

        _lastAspectRatio = MiniPlayerLayout.SanitizeAspectRatio(aspectRatio);
        HandleDisplayChangedCore();
    }

    /// <summary>
    /// Re-places the floating mini player after the display configuration changed, using the aspect ratio
    /// already known, so a removed monitor or a resolution change never strands it off-screen.
    /// </summary>
    private void HandleDisplayChangedCore()
    {
        if (_isDisposed || !_isActive)
        {
            return;
        }

        try
        {
            var workArea = CurrentWorkArea;
            if (workArea.IsEmpty)
            {
                return;
            }

            var current = CurrentBounds;
            if (current.IsEmpty)
            {
                return;
            }

            var restored = MiniPlayerLayout.RestoreOrDefault(current, workArea, _lastAspectRatio);
            if (!restored.IsEmpty)
            {
                ApplyBounds(restored);
                _normalState.LastMiniPlayerBounds = restored;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not re-place the mini player after a display change.");
        }
    }

    private DisplayChangeHook? TryCreateDisplayChangeHook()
    {
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            return handle == IntPtr.Zero ? null : new DisplayChangeHook(handle, HandleDisplayChangedCore, _logger);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not watch for display changes for the mini player.");
            return null;
        }
    }

    private void AttachAppWindowChanged()
    {
        var appWindow = AppWindowOrNull;
        if (appWindow == null)
        {
            return;
        }

        appWindow.Changed -= OnAppWindowChanged;
        appWindow.Changed += OnAppWindowChanged;
    }

    private void DetachAppWindowChanged()
    {
        var appWindow = AppWindowOrNull;
        if (appWindow == null)
        {
            return;
        }

        appWindow.Changed -= OnAppWindowChanged;
    }

    /// <summary>
    /// Keeps a floating mini player on screen when its window is minimized by a route that bypasses the
    /// disabled minimize button (Win+Down, or the taskbar's Minimize). The window is restored rather than
    /// hidden, so the picture stays visible and playback keeps running.
    /// </summary>
    /// <remarks>
    /// This window owns the LibVLC surface, so another window cannot show the same session without a second
    /// engine and a reopened media. Refusing the minimize is the smallest safe way to keep the floating
    /// player visible for the embedded player, whose window is River's own window.
    /// </remarks>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isDisposed || !_isActive || !args.DidPresenterChange)
        {
            return;
        }

        try
        {
            if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            {
                presenter.Restore();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not keep the floating mini player visible after a minimize.");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        _displayChangeHook?.Dispose();
        _displayChangeHook = null;
        DetachAppWindowChanged();

        if (_isActive)
        {
            _isActive = false;
            try
            {
                RestoreNormalChrome();
                _normalState.Restore(_window);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to restore the playback window while disposing the mini player.");
            }
        }
    }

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

    private void ApplyFloatingChrome()
    {
        if (AppWindowOrNull?.Presenter is OverlappedPresenter presenter)
        {
            // A floating video needs no system border or title bar: the compact HUD carries its own
            // controls, and dragging and resizing are handled by the player view itself so the video's
            // aspect ratio is always preserved.
            presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = _alwaysOnTopProvider?.Invoke() ?? true;

            presenter.PreferredMinimumWidth = MiniPlayerLayout.MinimumWidth;
            presenter.PreferredMinimumHeight = MiniPlayerLayout.MinimumHeight;
            presenter.PreferredMaximumWidth = MiniPlayerLayout.MaximumWidth;
            presenter.PreferredMaximumHeight = MiniPlayerLayout.MaximumHeight;
        }

        try
        {
            MiniPlayerWindowChrome.ApplyRoundedCorners(WinRT.Interop.WindowNative.GetWindowHandle(_window));
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not apply rounded corners to the mini player.");
        }
    }

    private void RestoreNormalChrome()
    {
        if (AppWindowOrNull?.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = false;
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: true);
        }

        try
        {
            MiniPlayerWindowChrome.ClearRoundedCorners(WinRT.Interop.WindowNative.GetWindowHandle(_window));
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not clear the mini player's rounded corners.");
        }
    }

    private void ApplyBounds(MiniPlayerBounds bounds)
    {
        if (bounds.IsEmpty)
        {
            return;
        }

        var appWindow = AppWindowOrNull;
        if (appWindow == null)
        {
            return;
        }

        try
        {
            var scale = GetDpiScale(_window);
            appWindow.MoveAndResize(new RectInt32(
                (int)Math.Round(bounds.X * scale),
                (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale),
                (int)Math.Round(bounds.Height * scale)));
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not move or resize the mini player window.");
        }
    }

    /// <summary>
    /// Physical pixels per DIP for this window's monitor. Re-read on every use, because dragging the mini
    /// player to another monitor changes it.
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

    /// <summary>
    /// The presentation a playback window had before it became a mini player, so restoring it is exact.
    /// </summary>
    private sealed class NormalWindowState
    {
        private MiniPlayerBounds _normalBounds;
        private bool _hasNormalBounds;
        private bool _wasMaximized;

        /// <summary>
        /// The last floating position in DIPs, kept for the lifetime of this window so re-entering mini
        /// mode puts the mini player back where the user left it.
        /// </summary>
        public MiniPlayerBounds? LastMiniPlayerBounds { get; set; }

        public bool Capture(Window window)
        {
            try
            {
                var appWindow = window.AppWindow;
                var scale = GetDpiScale(window);
                var position = appWindow.Position;
                var size = appWindow.Size;

                _normalBounds = new MiniPlayerBounds(
                    (int)Math.Round(position.X / scale),
                    (int)Math.Round(position.Y / scale),
                    (int)Math.Round(size.Width / scale),
                    (int)Math.Round(size.Height / scale));
                _hasNormalBounds = !_normalBounds.IsEmpty;

                _wasMaximized = appWindow.Presenter is OverlappedPresenter
                {
                    State: OverlappedPresenterState.Maximized
                };

                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Restore(Window window)
        {
            try
            {
                var appWindow = window.AppWindow;

                if (appWindow.Presenter is OverlappedPresenter presenter &&
                    presenter.State is OverlappedPresenterState.Minimized or OverlappedPresenterState.Maximized)
                {
                    presenter.Restore();
                }

                if (!_hasNormalBounds)
                {
                    return;
                }

                var scale = GetDpiScale(window);
                appWindow.MoveAndResize(new RectInt32(
                    (int)Math.Round(_normalBounds.X * scale),
                    (int)Math.Round(_normalBounds.Y * scale),
                    (int)Math.Round(_normalBounds.Width * scale),
                    (int)Math.Round(_normalBounds.Height * scale)));

                if (_wasMaximized && appWindow.Presenter is OverlappedPresenter maximizable)
                {
                    maximizable.Maximize();
                }
            }
            catch
            {
                // Best effort: the window stays usable at its current size.
            }
        }
    }
}