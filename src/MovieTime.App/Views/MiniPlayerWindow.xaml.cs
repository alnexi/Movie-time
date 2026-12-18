using System;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core.Playback;
using MovieTime.Core.Theme;
using Windows.System;
using Windows.UI.Core;

namespace MovieTime.App.Views;

/// <summary>
/// The Floating Mini Player: a separate, compact, borderless playback window that displays the same
/// video the original River playback window was showing.
/// </summary>
/// <remarks>
/// <para>
/// The window never owns a playback session of its own. Its <see cref="SwapChainPanel"/> displays the
/// playback session's existing Direct3D11 composition swap chain, which the
/// <see cref="MiniPlayerWindowController"/> attaches to this panel while the mini player is active and
/// back to the original playback window's panel when it is restored. LibVLC therefore keeps rendering
/// the same media with the same position, play state, speed, volume and tracks.
/// </para>
/// <para>
/// Its only HUD is a four-button Classic-inspired capsule — rewind 10 seconds, play/pause, forward
/// 10 seconds and restore — that appears when the pointer enters or moves over the mini player and
/// fades away again after a short inactivity period. Dragging and aspect-preserving resizing are
/// handled through the window's own handle, and the window and its video are both rounded to the same
/// outline.
/// </para>
/// </remarks>
public sealed partial class MiniPlayerWindow : Window
{
    /// <summary>How long the four HUD buttons stay on screen after the pointer stops moving.</summary>
    public static readonly TimeSpan HudInactivityTimeout = TimeSpan.FromMilliseconds(2200);

    private const double DragThresholdDip = 3.0;

    private readonly PlayerViewModel _viewModel;
    private readonly MiniPlayerWindowController _controller;

    private PlaybackResizeInteractor? _resizeInteractor;
    private DispatcherTimer? _hudTimer;
    private Storyboard? _hudStoryboard;
    private CompositionRoundedRectangleGeometry? _videoClipGeometry;
    private MiniPlayerBounds _lastKnownBounds = MiniPlayerBounds.Empty;
    private Windows.Foundation.Point? _lastPointerPosition;
    private Windows.Foundation.Point _pressPosition;
    private MiniPlayerResizeEdge _currentCursorEdge = MiniPlayerResizeEdge.None;
    private bool _isLoaded;
    private bool _isDisposed;
    private bool _isWindowActive;
    private bool _areControlsVisible;
    private bool _isPointerDown;
    private bool _isPendingDrag;

    private static readonly PlaybackCursorCoordinator<MiniPlayerWindow> CursorCoordinator = new(SetNativeCursorVisible);

    public PlayerViewModel ViewModel => _viewModel;

    /// <summary>
    /// Raised when the user asks to return the video to the original River playback window (the
    /// Restore button, Escape, Shift+M or a double-click on the video).
    /// </summary>
    public event Action? RestoreRequested;

    public MiniPlayerWindow(PlayerViewModel viewModel, MiniPlayerWindowController controller)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));

        InitializeComponent();

        Title = string.IsNullOrWhiteSpace(_viewModel.MovieTitle) ? "River Mini Player" : _viewModel.MovieTitle;

        this.Activated += OnWindowActivated;
        this.Closed += OnWindowClosed;

        MiniRoot.Loaded += OnRootLoaded;
        MiniRoot.Unloaded += OnRootUnloaded;

        // Observe pointer activity even over the HUD buttons, so moving over a control keeps the HUD awake.
        MiniRoot.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnPointerEntered), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnPointerExited), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), handledEventsToo: true);

        // Window drag and edge resize. Registered with handledEventsToo so the resize bands, which are
        // their own elements, still reach these handlers.
        MiniRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMovedWhilePressed), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnRootPointerReleased), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnRootPointerCaptureLost), handledEventsToo: true);
        MiniRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);

        VideoPanel.SizeChanged += OnVideoPanelSizeChanged;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyHudAppearance(_viewModel.HudAppearance);

        if (AppWindow != null)
        {
            AppWindow.Changed += OnAppWindowChanged;
        }
    }

    /// <summary>
    /// The video panel whose composition swap chain this window displays while the mini player is active.
    /// </summary>
    public SwapChainPanel VideoSurface => VideoPanel;

    /// <summary>The last bounds applied to this window, in device-independent pixels.</summary>
    public MiniPlayerBounds LastKnownBounds => _lastKnownBounds;

    /// <summary>
    /// Configures the window before it is shown: borderless floating chrome, always-on-top, remembered
    /// size limits, native rounded corners and the compact starting bounds. Returns nothing; failures
    /// leave the window usable at default chrome.
    /// </summary>
    public void Prepare(MiniPlayerBounds target, double aspectRatio, bool alwaysOnTop, double ownerDpiScale)
    {
        try
        {
            if (AppWindow?.Presenter is OverlappedPresenter presenter)
            {
                // A floating video window needs no system border or title bar: the compact HUD carries
                // its controls, and dragging and resizing are handled so the video's aspect ratio is
                // always preserved.
                presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = alwaysOnTop;

                var scale = ownerDpiScale > 0 ? ownerDpiScale : 1.0;
                presenter.PreferredMinimumWidth = (int)Math.Round(MiniPlayerLayout.MinimumWidth * scale);
                presenter.PreferredMinimumHeight = (int)Math.Round(MiniPlayerLayout.MinimumHeight * scale);
                presenter.PreferredMaximumWidth = (int)Math.Round(MiniPlayerLayout.MaximumWidth * scale);
                presenter.PreferredMaximumHeight = (int)Math.Round(MiniPlayerLayout.MaximumHeight * scale);
            }
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not configure the mini player's window chrome.");
        }

        try
        {
            MiniPlayerWindowChrome.ApplyRoundedCorners(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not apply rounded corners to the mini player window.");
        }

        // Position the window before it is shown, so it opens directly at its compact size instead of
        // appearing large for a frame.
        ApplyBounds(target, ownerDpiScale);
    }

    /// <summary>The bounds this window currently occupies, in device-independent pixels.</summary>
    public MiniPlayerBounds CurrentBounds
    {
        get
        {
            try
            {
                var appWindow = AppWindow;
                if (appWindow == null || appWindow.Size.Width <= 0 || appWindow.Size.Height <= 0)
                {
                    return _lastKnownBounds;
                }

                var scale = GetDpiScale();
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
                return _lastKnownBounds;
            }
        }
    }

    /// <summary>The monitor work area holding this window, in device-independent pixels.</summary>
    public MiniPlayerBounds CurrentWorkArea => MiniPlayerWindowController.GetWorkArea(this);

    /// <summary>Physical pixels per device-independent pixel on this window's current monitor.</summary>
    public double GetDpiScale()
    {
        try
        {
            var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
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

    /// <summary>
    /// Moves and resizes the mini player to <paramref name="bounds"/> (device-independent pixels).
    /// The rounded window region is refreshed for the new size on Windows builds without DWM rounding.
    /// </summary>
    public void ApplyBounds(MiniPlayerBounds bounds, double? dpiScaleOverride = null)
    {
        if (_isDisposed || bounds.IsEmpty)
        {
            return;
        }

        try
        {
            var appWindow = AppWindow;
            if (appWindow == null)
            {
                return;
            }

            var scale = dpiScaleOverride ?? GetDpiScale();
            var pixelWidth = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            var pixelHeight = Math.Max(1, (int)Math.Round(bounds.Height * scale));
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                (int)Math.Round(bounds.X * scale),
                (int)Math.Round(bounds.Y * scale),
                pixelWidth,
                pixelHeight));

            _lastKnownBounds = bounds;
            MiniPlayerWindowChrome.ApplyRoundedRegion(
                WinRT.Interop.WindowNative.GetWindowHandle(this),
                pixelWidth,
                pixelHeight,
                scale);
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not move or resize the mini player window.");
        }
    }

    /// <summary>Re-applies the always-on-top preference while the mini player is showing.</summary>
    public void ApplyAlwaysOnTop(bool alwaysOnTop)
    {
        try
        {
            if (AppWindow?.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = alwaysOnTop;
            }
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not change the mini player's always-on-top state.");
        }
    }

    /// <summary>Gives the mini player keyboard focus so playback shortcuts work right away.</summary>
    public void FocusForPlayback()
    {
        try
        {
            if (!MiniRoot.Focus(FocusState.Programmatic))
            {
                PlayPauseButton.Focus(FocusState.Programmatic);
            }
        }
        catch
        {
            // Focus is best effort; the window still receives pointer and window input.
        }
    }

    // ================= VIEW MODEL =================

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.HudAppearance))
        {
            RunOnUi(() => ApplyHudAppearance(_viewModel.HudAppearance));
        }
        else if (e.PropertyName == nameof(PlayerViewModel.MovieTitle))
        {
            RunOnUi(() =>
            {
                Title = string.IsNullOrWhiteSpace(_viewModel.MovieTitle) ? "River Mini Player" : _viewModel.MovieTitle;
            });
        }
    }

    private void RunOnUi(Action action)
    {
        var dispatcher = DispatcherQueue;
        if (dispatcher != null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() => action());
            return;
        }

        action();
    }

    /// <summary>
    /// Applies the active HUD appearance (Tinted or Liquid Glass) to the mini player's capsule, so it
    /// matches whichever appearance the user has chosen for the player.
    /// </summary>
    public void ApplyHudAppearance(PlayerHudAppearance appearance)
    {
        try
        {
            bool isTransparent = PlayerHudAppearanceHelper.Sanitize(appearance) == PlayerHudAppearance.Transparent;

            var surface = isTransparent
                ? MiniRoot.Resources["LiquidGlassSurfaceBrush"] as Brush
                : MiniRoot.Resources["HudTintedPillBrush"] as Brush;
            var border = isTransparent
                ? MiniRoot.Resources["LiquidGlassBorderBrush"] as Brush
                : MiniRoot.Resources["HudTintedPillBorderBrush"] as Brush;

            if (HudCapsule != null)
            {
                HudCapsule.Background = surface;
                HudCapsule.BorderBrush = border;
            }
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not apply the HUD appearance to the mini player.");
        }
    }

    // ================= ROUNDED VIDEO AND WINDOW SHAPE =================

    private void OnVideoPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateVideoClip();
    }

    /// <summary>
    /// Clips the video panel's visual to the same rounded rectangle as the window, so the video's
    /// corners follow the window's rounded outline and no square video corner is visible inside it.
    /// </summary>
    private void UpdateVideoClip()
    {
        if (_isDisposed || VideoPanel == null)
        {
            return;
        }

        var width = VideoPanel.ActualWidth;
        var height = VideoPanel.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(VideoPanel);
            if (_videoClipGeometry == null)
            {
                var compositor = visual.Compositor;
                _videoClipGeometry = compositor.CreateRoundedRectangleGeometry();
                visual.Clip = compositor.CreateGeometricClip(_videoClipGeometry);
            }

            _videoClipGeometry.Size = new Vector2((float)width, (float)height);
            _videoClipGeometry.CornerRadius = new Vector2(
                (float)MiniPlayerWindowChrome.CornerRadiusDip,
                (float)MiniPlayerWindowChrome.CornerRadiusDip);
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Could not clip the mini player video to its rounded shape.");
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isDisposed)
        {
            return;
        }

        if (args.DidPositionChange || args.DidSizeChange)
        {
            var bounds = CurrentBounds;
            if (!bounds.IsEmpty)
            {
                _lastKnownBounds = bounds;
            }
        }
    }

    // ================= WINDOW LIFECYCLE =================

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _isLoaded = true;
        ApplyHudAppearance(_viewModel.HudAppearance);
        UpdateVideoClip();
        InitializeResizeInteractor();
        RevealControls(animate: true);
        StartHudTimer();
        FocusForPlayback();
        SynchronizeMouseCursor();
    }

    private void OnRootUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        StopHudTimer();
        _resizeInteractor?.Dispose();
        _resizeInteractor = null;
        RestoreMouseCursor();
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        _isWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;

        if (_isWindowActive)
        {
            RevealControls(animate: true);
            RestartHudTimer();
        }
        else
        {
            RestoreMouseCursor();
        }

        SynchronizeMouseCursor();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isLoaded = false;
        StopHudTimer();
        _hudStoryboard?.Stop();
        _hudStoryboard = null;
        _resizeInteractor?.Dispose();
        _resizeInteractor = null;
        RestoreMouseCursor();
        _videoClipGeometry = null;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        VideoPanel.SizeChanged -= OnVideoPanelSizeChanged;
        try
        {
            if (AppWindow != null)
            {
                AppWindow.Changed -= OnAppWindowChanged;
            }
        }
        catch
        {
            // The window handle may already be gone while closing.
        }

        this.Activated -= OnWindowActivated;
        this.Closed -= OnWindowClosed;
        MiniRoot.Loaded -= OnRootLoaded;
        MiniRoot.Unloaded -= OnRootUnloaded;
    }

    private void InitializeResizeInteractor()
    {
        if (_resizeInteractor != null)
        {
            return;
        }

        try
        {
            _resizeInteractor = new PlaybackResizeInteractor(
                WinRT.Interop.WindowNative.GetWindowHandle(this),
                _controller,
                () => _viewModel.AspectRatioForMiniPlayer);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to prepare the mini player's drag and resize handling.");
        }
    }

    // ================= POINTER ACTIVITY AND HUD VISIBILITY =================

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        RevealControls(animate: true);
        RestartHudTimer();
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        var position = e.GetCurrentPoint(MiniRoot).Position;
        if (_lastPointerPosition is { } last &&
            Math.Abs(position.X - last.X) < 0.5 &&
            Math.Abs(position.Y - last.Y) < 0.5)
        {
            return;
        }

        _lastPointerPosition = position;
        RevealControls(animate: true);
        RestartHudTimer();
        UpdateResizeCursor(position);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _lastPointerPosition = null;
        _currentCursorEdge = MiniPlayerResizeEdge.None;
        _resizeInteractor?.SetActiveEdge(MiniPlayerResizeEdge.None);
        ApplyCursorShape(MiniPlayerHitTester.GetCursorName(MiniPlayerResizeEdge.None));
        RestartHudTimer();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        RestartHudTimer();
    }

    private void UpdateResizeCursor(Windows.Foundation.Point position)
    {
        if (_resizeInteractor == null || _isPointerDown)
        {
            return;
        }

        var edge = MiniPlayerHitTester.HitTest(position.X, position.Y, MiniRoot.ActualWidth, MiniRoot.ActualHeight);
        if (edge == _currentCursorEdge)
        {
            return;
        }

        _currentCursorEdge = edge;
        _resizeInteractor.SetActiveEdge(edge);
        ApplyCursorShape(MiniPlayerHitTester.GetCursorName(edge));
    }

    private void ApplyCursorShape(string cursorName)
    {
        if (Enum.TryParse<InputSystemCursorShape>(cursorName, ignoreCase: false, out var shape))
        {
            MiniRoot.SetCursorShape(shape);
        }
        else
        {
            MiniRoot.SetCursorShape(InputSystemCursorShape.Arrow);
        }
    }

    private void RevealControls(bool animate)
    {
        if (_isDisposed)
        {
            return;
        }

        HudLayer.IsHitTestVisible = true;
        _areControlsVisible = true;
        SynchronizeMouseCursor();

        if (HudLayer.Opacity >= 0.999)
        {
            return;
        }

        AnimateHud(opacity: 1, translateY: 0, durationMs: animate ? 140 : 0);
    }

    private void HideControls(bool immediate)
    {
        HudLayer.IsHitTestVisible = false;
        _areControlsVisible = false;
        SynchronizeMouseCursor();

        if (immediate)
        {
            _hudStoryboard?.Stop();
            _hudStoryboard = null;
            HudLayer.Opacity = 0;
            HudTransform.TranslateY = 4;
            return;
        }

        AnimateHud(opacity: 0, translateY: 4, durationMs: 200);
    }

    /// <summary>
    /// One short fade, driven only by state changes: nothing animates while the HUD is settled.
    /// </summary>
    private void AnimateHud(double opacity, double translateY, int durationMs)
    {
        _hudStoryboard?.Stop();
        _hudStoryboard = null;

        if (durationMs <= 0)
        {
            HudLayer.Opacity = opacity;
            HudTransform.TranslateY = translateY;
            return;
        }

        var storyboard = new Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var easing = new CubicEase { EasingMode = opacity > 0.5 ? EasingMode.EaseOut : EasingMode.EaseIn };

        var opacityAnimation = new DoubleAnimation
        {
            From = HudLayer.Opacity,
            To = opacity,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacityAnimation, HudLayer);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
        storyboard.Children.Add(opacityAnimation);

        var translateAnimation = new DoubleAnimation
        {
            From = HudTransform.TranslateY,
            To = translateY,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(translateAnimation, HudTransform);
        Storyboard.SetTargetProperty(translateAnimation, "TranslateY");
        storyboard.Children.Add(translateAnimation);

        _hudStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_hudStoryboard, storyboard))
            {
                return;
            }

            _hudStoryboard = null;
            HudLayer.Opacity = opacity;
            HudTransform.TranslateY = translateY;
        };
        storyboard.Begin();
    }

    private void StartHudTimer()
    {
        _hudTimer ??= CreateHudTimer();
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void RestartHudTimer()
    {
        if (_isLoaded && !_isDisposed)
        {
            StartHudTimer();
        }
    }

    private void StopHudTimer()
    {
        _hudTimer?.Stop();
    }

    private DispatcherTimer CreateHudTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = HudInactivityTimeout
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_isDisposed)
            {
                return;
            }

            // Never hide the controls while a resize drag or a pending window drag is being held.
            if (_isPointerDown || _isPendingDrag || _resizeInteractor is { IsResizing: true })
            {
                timer.Start();
                return;
            }

            HideControls(immediate: false);
        };
        return timer;
    }

    // ================= CURSOR =================

    /// <summary>
    /// Hides the pointer over an idle floating video, using the same shared cursor coordinator the
    /// normal player uses, so two playback windows can never fight over the system cursor.
    /// </summary>
    private void SynchronizeMouseCursor()
    {
        bool shouldHide = _isLoaded &&
                          !_isDisposed &&
                          _isWindowActive &&
                          !_areControlsVisible &&
                          IsPointerInsideClientArea();

        if (shouldHide)
        {
            CursorCoordinator.Hide(this);
        }
        else
        {
            CursorCoordinator.Restore(this);
        }
    }

    private void RestoreMouseCursor() => CursorCoordinator.Restore(this);

    private bool IsPointerInsideClientArea()
    {
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (handle == IntPtr.Zero ||
                !GetCursorPos(out var point) ||
                !GetClientRect(handle, out var clientRect))
            {
                return false;
            }

            var origin = new NativePoint { X = 0, Y = 0 };
            if (!ClientToScreen(handle, ref origin))
            {
                return false;
            }

            return point.X >= origin.X && point.X < origin.X + clientRect.Right &&
                   point.Y >= origin.Y && point.Y < origin.Y + clientRect.Bottom;
        }
        catch
        {
            return false;
        }
    }

    // ================= WINDOW DRAG AND RESIZE =================

    /// <summary>
    /// Starts a resize when the press is on an edge band, or arms a window drag when the press is on
    /// the video. The drag is only handed to the window manager once the pointer actually moves, so a
    /// plain click on the video or a double-click is not swallowed by the system move loop. Presses on
    /// the HUD buttons are left to the buttons.
    /// </summary>
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isLoaded || _isDisposed || _resizeInteractor == null)
        {
            return;
        }

        var point = e.GetCurrentPoint(MiniRoot);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsSourceInsideButton(source))
        {
            return;
        }

        _isPointerDown = true;
        _isPendingDrag = false;
        _lastPointerPosition = point.Position;
        RestartHudTimer();

        var edge = IsSourceInsideHud(source)
            ? MiniPlayerResizeEdge.None
            : MiniPlayerHitTester.HitTest(point.Position.X, point.Position.Y, MiniRoot.ActualWidth, MiniRoot.ActualHeight);

        if (edge != MiniPlayerResizeEdge.None && _resizeInteractor.BeginResize(edge))
        {
            MiniRoot.CapturePointer(e.Pointer);
            SynchronizeMouseCursor();
            e.Handled = true;
            return;
        }

        _isPendingDrag = true;
        _pressPosition = point.Position;
        try
        {
            MiniRoot.CapturePointer(e.Pointer);
        }
        catch
        {
            // Best effort capture.
        }
    }

    private void OnPointerMovedWhilePressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isLoaded || _isDisposed)
        {
            return;
        }

        if (_resizeInteractor is { IsResizing: true })
        {
            _resizeInteractor.UpdateResize();
            e.Handled = true;
            return;
        }

        if (!_isPendingDrag)
        {
            return;
        }

        var point = e.GetCurrentPoint(MiniRoot);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndPointerInteraction(e);
            return;
        }

        var deltaX = point.Position.X - _pressPosition.X;
        var deltaY = point.Position.Y - _pressPosition.Y;
        if ((deltaX * deltaX) + (deltaY * deltaY) < DragThresholdDip * DragThresholdDip)
        {
            return;
        }

        _isPendingDrag = false;
        _isPointerDown = false;
        try
        {
            MiniRoot.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Best effort release.
        }

        // Hand the drag to the window manager through the caption message: the window moves with the
        // pointer using Windows' own movement behaviour, on this window's own handle.
        _resizeInteractor?.BeginDrag();
        e.Handled = true;
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndPointerInteraction(e);
    }

    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        EndPointerInteraction(e);
    }

    private void EndPointerInteraction(PointerRoutedEventArgs e)
    {
        _isPointerDown = false;
        _isPendingDrag = false;

        if (_resizeInteractor is { IsResizing: true })
        {
            _resizeInteractor.EndResize();
        }

        try
        {
            MiniRoot.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Best effort release.
        }

        RestartHudTimer();
        SynchronizeMouseCursor();
    }

    // ================= DOUBLE-CLICK AND HUD ACTIONS =================

    private void OnMiniRootDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsSourceInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        RestoreRequested?.Invoke();
        e.Handled = true;
    }

    private void OnRestoreClicked(object sender, RoutedEventArgs e)
    {
        RestoreRequested?.Invoke();
    }

    private bool IsSourceInsideHud(DependencyObject? source)
    {
        var current = source;
        while (current != null && !ReferenceEquals(current, MiniRoot))
        {
            if (ReferenceEquals(current, HudLayer))
            {
                return true;
            }

            if (current is Button or Slider or ToggleButton or TextBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private bool IsSourceInsideButton(DependencyObject? source)
    {
        var current = source;
        while (current != null && !ReferenceEquals(current, MiniRoot))
        {
            if (current is Button or ToggleButton)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    // ================= KEYBOARD =================

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        // When one of the HUD buttons has focus, Space and Enter belong to that button.
        if ((e.Key is VirtualKey.Space or VirtualKey.Enter) &&
            FocusManager.GetFocusedElement(MiniRoot.XamlRoot) is Button)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Escape:
                RestoreRequested?.Invoke();
                e.Handled = true;
                return;

            case VirtualKey.Space:
            case VirtualKey.K:
                _viewModel.PlayPauseCommand.Execute(null);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.M:
                if (IsShiftDown())
                {
                    RestoreRequested?.Invoke();
                }
                else
                {
                    _viewModel.ToggleMuteCommand.Execute(null);
                }

                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.Up:
                _viewModel.StepVolume(5);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.Down:
                _viewModel.StepVolume(-5);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.Left:
                _viewModel.StepSeek(-5000);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.Right:
                _viewModel.StepSeek(5000);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.J:
                _viewModel.StepSeek(-10000);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case VirtualKey.L:
                _viewModel.StepSeek(10000);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case (VirtualKey)187:
            case VirtualKey.Add:
                _viewModel.StepSpeed(0.1f);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;

            case (VirtualKey)189:
            case VirtualKey.Subtract:
                _viewModel.StepSpeed(-0.1f);
                RevealControls(animate: true);
                RestartHudTimer();
                e.Handled = true;
                return;
        }
    }

    private static bool IsShiftDown()
    {
        try
        {
            var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            return state.HasFlag(CoreVirtualKeyStates.Down);
        }
        catch
        {
            return false;
        }
    }

    // ================= NATIVE HELPERS =================

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr windowHandle);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr windowHandle, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr windowHandle, ref NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ShowCursor([MarshalAs(UnmanagedType.Bool)] bool show);

    private static void SetNativeCursorVisible(bool visible) => ShowCursor(visible);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
