using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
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
/// The compact floating surface for the Floating Mini Player: the video is dominant, the controls are a
/// single quiet line that appears on pointer movement and fades away again, and every control is the same
/// command the normal player uses on the same <see cref="PlayerViewModel"/>.
/// </summary>
/// <remarks>
/// This view hosts the very same <c>VideoView</c> the normal player renders into, moved into this view's
/// visual tree by <see cref="AdoptVideoSurface"/>. Nothing about the playback session changes: the LibVLC
/// instance, the media, the position, the audio output, the selected tracks, the speed and the volume all
/// continue exactly as they were.
/// </remarks>
public sealed partial class MiniPlayerView : UserControl
{
    /// <summary>How long the controls stay on screen after the pointer stops moving.</summary>
    public static readonly TimeSpan ControlsInactivityTimeout = TimeSpan.FromMilliseconds(2200);

    private DispatcherTimer? _controlsTimer;
    private Storyboard? _controlsStoryboard;
    private PlayerViewModel? _subscribedViewModel;
    private MiniPlayerWindowController? _windowController;
    private Window? _hostWindow;
    private PlaybackResizeInteractor? _resizeInteractor;
    private Windows.Foundation.Point? _lastPointerPosition;
    private bool _isViewLoaded;
    private bool _isMiniPlayerActive;
    private bool _isPlaybackWindowActive;
    private bool _isDraggingTimeline;
    private bool _areControlsVisible;

    private static readonly PlaybackCursorCoordinator<MiniPlayerView> CursorCoordinator = new(SetNativeCursorVisible);

    public MiniPlayerView()
    {
        InitializeComponent();

        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
        this.KeyDown += OnKeyDown;
        this.RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);

        // Observe pointer movement even over controls, so moving over a button keeps the layer awake.
        this.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        this.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnPointerEntered), handledEventsToo: true);
        this.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnPointerExited), handledEventsToo: true);
        this.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), handledEventsToo: true);

        // Window drag and edge resize. Registered with handledEventsToo so the resize bands, which are their
        // own elements, still reach this handler.
        MiniPlayerRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
        MiniPlayerRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), handledEventsToo: true);
        MiniPlayerRoot.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnRootPointerReleased), handledEventsToo: true);
        MiniPlayerRoot.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnRootPointerCaptureLost), handledEventsToo: true);

        // Timeline scrubbing mirrors the Minimal HUD: only user-driven changes seek.
        MiniTimelineSlider.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnTimelinePointerPressed),
            handledEventsToo: true);
        MiniTimelineSlider.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnTimelinePointerMoved),
            handledEventsToo: true);
        MiniTimelineSlider.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnTimelinePointerReleased),
            handledEventsToo: true);
        MiniTimelineSlider.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnTimelinePointerCaptureLost),
            handledEventsToo: true);
    }

    public PlayerViewModel? ViewModel
    {
        get => DataContext as PlayerViewModel;
        set => DataContext = value;
    }

    /// <summary>The native surface this view is currently showing, once adopted.</summary>
    public LibVLCSharp.Platforms.Windows.VideoView? HostedVideoView { get; private set; }

    /// <summary>
    /// Raised when the user asks to leave mini mode (restore button, close, Escape, or Shift+M).
    /// </summary>
    public event Action? RestoreRequested;

    /// <summary>
    /// Raised when the user asks to close playback entirely from the mini player.
    /// </summary>
    public event Action? CloseRequested;

    /// <summary>
    /// Adopts the playback window's existing video surface into this view.
    /// </summary>
    /// <remarks>
    /// The <c>VideoView</c> is detached from the normal player's tree and attached here, keeping the same
    /// instance and therefore the same Direct3D swap chain and LibVLC output. This is the mechanism that
    /// makes the transition continuous: no second surface, no second engine, no reopen.
    /// </remarks>
    public bool AdoptVideoSurface(LibVLCSharp.Platforms.Windows.VideoView videoView)
    {
        ArgumentNullException.ThrowIfNull(videoView);

        try
        {
            // Removing it from the normal player's grid first keeps one parent per element.
            if (videoView.Parent is Panel previousParent)
            {
                previousParent.Children.Remove(videoView);
            }

            SurfaceHost.Children.Clear();
            SurfaceHost.Children.Add(videoView);
            HostedVideoView = videoView;

            // Keep the video under the scrims and controls rather than on top of them.
            Panel.SetZIndex(videoView, 0);

            return true;
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to adopt the video surface into the mini player.");
            return false;
        }
    }

    /// <summary>
    /// Detaches the hosted surface so the normal player can adopt it back. The surface is kept alive by the
    /// returning window; this only releases this view's reference.
    /// </summary>
    public LibVLCSharp.Platforms.Windows.VideoView? ReleaseVideoSurface()
    {
        var videoView = HostedVideoView;
        HostedVideoView = null;

        try
        {
            SurfaceHost.Children.Clear();
        }
        catch (Exception ex)
        {
            App.Logger?.LogDebug(ex, "Failed to release the mini player's video surface.");
        }

        return videoView;
    }

    /// <summary>
    /// Binds this view to the playback window that owns it, so restoring and closing work the same way the
    /// normal player's controls do.
    /// </summary>
    public void UseHostWindow(Window window, MiniPlayerWindowController windowController)
    {
        _hostWindow = window ?? throw new ArgumentNullException(nameof(window));
        _windowController = windowController ?? throw new ArgumentNullException(nameof(windowController));
    }

    /// <summary>
    /// Sets whether this view is currently the active mini player. Used to decide whether window-level
    /// input handling and the controls timer should run.
    /// </summary>
    public void SetMiniPlayerActive(bool isActive)
    {
        if (_isMiniPlayerActive == isActive)
        {
            return;
        }

        _isMiniPlayerActive = isActive;

        if (isActive)
        {
            RevealControls(animate: true);
            StartControlsTimer();
            SynchronizeMouseCursor();
            FocusForPlayback();
        }
        else
        {
            StopControlsTimer();
            HideControls(immediate: true);
            _resizeInteractor?.EndResize();
        }
    }

    /// <summary>
    /// Applies the active HUD appearance (Tinted or Liquid Glass) to the mini player's surfaces, so it
    /// matches whichever appearance the user has chosen for the player.
    /// </summary>
    public void ApplyHudAppearance(PlayerHudAppearance appearance)
    {
        bool isTransparent = PlayerHudAppearanceHelper.Sanitize(appearance) == PlayerHudAppearance.Transparent;

        var surface = isTransparent
            ? this.Resources["LiquidGlassSurfaceBrush"] as Microsoft.UI.Xaml.Media.Brush
            : this.Resources["HudTintedPillBrush"] as Microsoft.UI.Xaml.Media.Brush;
        var border = isTransparent
            ? this.Resources["LiquidGlassBorderBrush"] as Microsoft.UI.Xaml.Media.Brush
            : this.Resources["HudTintedPillBorderBrush"] as Microsoft.UI.Xaml.Media.Brush;

        if (ControlsSurface != null)
        {
            ControlsSurface.Background = surface;
            ControlsSurface.BorderBrush = border;
        }
    }

    public void FocusForPlayback()
    {
        try
        {
            this.Focus(FocusState.Programmatic);
        }
        catch
        {
            // Focus is best effort; the window still receives pointer input.
        }
    }

    /// <summary>
    /// Updates whether this view's top-level window is active, so the mouse cursor is hidden only while the
    /// mini player actually has focus and is playing. Mirrors the normal player's own rule.
    /// </summary>
    public void SetPlaybackWindowActive(bool isActive)
    {
        _isPlaybackWindowActive = isActive;
        SynchronizeMouseCursor();
    }

    /// <summary>
    /// Re-places the mini player after a display change, so a monitor being removed, added or resized never
    /// leaves the floating window stranded off-screen.
    /// </summary>
    public void HandleDisplayChanged()
    {
        if (!_isMiniPlayerActive || _windowController == null)
        {
            return;
        }

        _windowController.HandleDisplayChanged(ViewModel?.AspectRatioForMiniPlayer ?? MiniPlayerLayout.DefaultAspectRatio);
    }

    /// <summary>
    /// Hides the pointer over an idle floating video, using the same shared cursor coordinator the normal
    /// player uses, so two playback windows can never fight over the system cursor.
    /// </summary>
    private void SynchronizeMouseCursor()
    {
        bool shouldHide = _isViewLoaded &&
                          _isMiniPlayerActive &&
                          _isPlaybackWindowActive &&
                          this.Visibility == Visibility.Visible &&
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

    private bool IsPointerInsideClientArea()
    {
        if (_hostWindow == null)
        {
            return false;
        }

        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(_hostWindow);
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

    /// <summary>
    /// Routes a keyboard shortcut from the hosting window into this view, so the mini player supports the
    /// same playback keys as the normal player without taking focus.
    /// </summary>
    public void HandlePlaybackKey(KeyRoutedEventArgs e) => OnKeyDown(this, e);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = true;
        AttachViewModelEvents();
        ApplyHudAppearance(ViewModel?.HudAppearance ?? PlayerHudAppearance.Tinted);
        InitializeResizeInteractor();

        if (_isMiniPlayerActive)
        {
            RevealControls(animate: true);
            StartControlsTimer();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = false;
        DetachViewModelEvents();
        StopControlsTimer();
        _resizeInteractor?.Dispose();
        _resizeInteractor = null;
        _lastPointerPosition = null;
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (this.Visibility == Visibility.Visible)
        {
            AttachViewModelEvents();
            if (_isMiniPlayerActive)
            {
                RevealControls(animate: true);
                StartControlsTimer();
            }
        }
        else
        {
            StopControlsTimer();
        }
    }

    private void AttachViewModelEvents()
    {
        var viewModel = ViewModel;
        if (ReferenceEquals(_subscribedViewModel, viewModel))
        {
            return;
        }

        DetachViewModelEvents();
        _subscribedViewModel = viewModel;
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void DetachViewModelEvents()
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PlayerViewModel viewModel)
        {
            return;
        }

        if (string.Equals(e.PropertyName, nameof(PlayerViewModel.HudAppearance), StringComparison.Ordinal))
        {
            RunOnUi(() => ApplyHudAppearance(viewModel.HudAppearance));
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
    /// Wires the drag and resize interactor to this window's native handle. The interactor needs the handle
    /// to move the window during a drag, which a borderless window cannot do for itself.
    /// </summary>
    private void InitializeResizeInteractor()
    {
        if (_resizeInteractor != null || _hostWindow == null || _windowController == null)
        {
            return;
        }

        try
        {
            _resizeInteractor = new PlaybackResizeInteractor(
                WinRT.Interop.WindowNative.GetWindowHandle(_hostWindow),
                _windowController,
                () => ViewModel?.AspectRatioForMiniPlayer ?? MiniPlayerLayout.DefaultAspectRatio);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to prepare the mini player's drag and resize handling.");
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        RevealControls(animate: true);
        RestartControlsTimer();
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isMiniPlayerActive)
        {
            return;
        }

        var position = e.GetCurrentPoint(this).Position;
        if (_lastPointerPosition is { } last &&
            Math.Abs(position.X - last.X) < 0.5 &&
            Math.Abs(position.Y - last.Y) < 0.5)
        {
            return;
        }

        _lastPointerPosition = position;

        // The controls are shown while the pointer is anywhere over the window, including over the video,
        // exactly as the normal player reveals its HUD.
        RevealControls(animate: true);
        RestartControlsTimer();
        UpdateResizeCursor(position);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _lastPointerPosition = null;
        RestartControlsTimer();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        RestartControlsTimer();
    }

    private void UpdateResizeCursor(Windows.Foundation.Point position)
    {
        if (_resizeInteractor == null)
        {
            return;
        }

        var edge = MiniPlayerHitTester.HitTest(
            position.X,
            position.Y,
            this.ActualWidth,
            this.ActualHeight);

        _resizeInteractor.SetActiveEdge(edge);
    }

    // ================= CONTROLS LAYER VISIBILITY =================

    private void RevealControls(bool animate)
    {
        if (!_isMiniPlayerActive || !_isViewLoaded)
        {
            return;
        }

        ControlsLayer.IsHitTestVisible = true;
        TitleBar.IsHitTestVisible = true;
        TopScrim.Opacity = 1;
        _areControlsVisible = true;
        SynchronizeMouseCursor();

        if (ControlsLayer.Opacity >= 0.999)
        {
            return;
        }

        AnimateControls(opacity: 1, translateY: 0, durationMs: animate ? 140 : 0);
    }

    private void HideControls(bool immediate)
    {
        ControlsLayer.IsHitTestVisible = false;
        TitleBar.IsHitTestVisible = false;
        TopScrim.Opacity = 0;
        _areControlsVisible = false;
        SynchronizeMouseCursor();

        if (immediate)
        {
            _controlsStoryboard?.Stop();
            _controlsStoryboard = null;
            ControlsLayer.Opacity = 0;
            ControlsTransform.TranslateY = 6;
            TitleBar.Opacity = 0;
            return;
        }

        AnimateControls(opacity: 0, translateY: 6, durationMs: 200);
    }

    /// <summary>
    /// One short fade, driven only by state changes: nothing animates while the controls are settled.
    /// The title row fades with them, so the picture is never permanently covered.
    /// </summary>
    private void AnimateControls(double opacity, double translateY, int durationMs)
    {
        _controlsStoryboard?.Stop();
        _controlsStoryboard = null;

        if (durationMs <= 0)
        {
            ControlsLayer.Opacity = opacity;
            ControlsTransform.TranslateY = translateY;
            TitleBar.Opacity = opacity;
            return;
        }

        var storyboard = new Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var easing = new CubicEase { EasingMode = opacity > 0.5 ? EasingMode.EaseOut : EasingMode.EaseIn };

        var opacityAnimation = new DoubleAnimation
        {
            From = ControlsLayer.Opacity,
            To = opacity,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacityAnimation, ControlsLayer);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
        storyboard.Children.Add(opacityAnimation);

        var titleAnimation = new DoubleAnimation
        {
            From = TitleBar.Opacity,
            To = opacity,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(titleAnimation, TitleBar);
        Storyboard.SetTargetProperty(titleAnimation, "Opacity");
        storyboard.Children.Add(titleAnimation);

        var translateAnimation = new DoubleAnimation
        {
            From = ControlsTransform.TranslateY,
            To = translateY,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(translateAnimation, ControlsTransform);
        Storyboard.SetTargetProperty(translateAnimation, "TranslateY");
        storyboard.Children.Add(translateAnimation);

        _controlsStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_controlsStoryboard, storyboard))
            {
                return;
            }

            _controlsStoryboard = null;
            ControlsLayer.Opacity = opacity;
            ControlsTransform.TranslateY = translateY;
            TitleBar.Opacity = opacity;
        };
        storyboard.Begin();
    }

    private void StartControlsTimer()
    {
        _controlsTimer ??= CreateControlsTimer();
        _controlsTimer.Stop();
        _controlsTimer.Start();
    }

    private void RestartControlsTimer()
    {
        if (!_isMiniPlayerActive)
        {
            return;
        }

        StartControlsTimer();
    }

    private void StopControlsTimer()
    {
        _controlsTimer?.Stop();
    }

    private DispatcherTimer CreateControlsTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = ControlsInactivityTimeout
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();

            // Never hide the controls while the pointer is being held down on them, so a slider drag or a
            // long press cannot make the controls disappear mid-interaction.
            if (_isMiniPlayerActive && !IsAnyPointerCaptured())
            {
                HideControls(immediate: false);
                SynchronizeMouseCursor();
            }
            else
            {
                timer.Start();
            }
        };
        return timer;
    }

    private bool IsAnyPointerCaptured() => _isDraggingTimeline;

    // ================= WINDOW DRAG AND RESIZE =================

    /// <summary>
    /// Starts a window drag when the pointer goes down on the video, or a resize when it goes down on an
    /// edge band. Presses on a control are left alone so buttons and the timeline behave normally.
    /// </summary>
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isMiniPlayerActive || _resizeInteractor == null)
        {
            return;
        }

        var point = e.GetCurrentPoint(MiniPlayerRoot);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (IsSourceInsideControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var edge = MiniPlayerHitTester.HitTest(point.Position.X, point.Position.Y, ActualWidth, ActualHeight);
        if (edge != MiniPlayerResizeEdge.None && _resizeInteractor.BeginResize(edge))
        {
            MiniPlayerRoot.CapturePointer(e.Pointer);
            SynchronizeMouseCursor();
            e.Handled = true;
            return;
        }

        // The interior drags the whole window, exactly like a title bar.
        _resizeInteractor.BeginDrag();
        e.Handled = true;
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resizeInteractor is not { IsResizing: true })
        {
            return;
        }

        _resizeInteractor.UpdateResize();
        e.Handled = true;
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndResizePointerInteraction(e.Pointer);
    }

    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        EndResizePointerInteraction(e.Pointer);
    }

    private void EndResizePointerInteraction(Microsoft.UI.Input.Pointer pointer)
    {
        if (_resizeInteractor is not { IsResizing: true })
        {
            return;
        }

        _resizeInteractor.EndResize();

        try
        {
            MiniPlayerRoot.ReleasePointerCapture(pointer);
        }
        catch
        {
            // Best effort release.
        }

        SynchronizeMouseCursor();
    }

    // ================= TIMELINE =================

    private void OnTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(MiniTimelineSlider);
        if (!point.Properties.IsLeftButtonPressed || MiniTimelineSlider.ActualWidth <= 0)
        {
            return;
        }

        _isDraggingTimeline = true;
        MiniTimelineSlider.CapturePointer(e.Pointer);

        var ratio = Math.Clamp(point.Position.X / MiniTimelineSlider.ActualWidth, 0.0, 1.0);
        MiniTimelineSlider.Value = ratio;
        ViewModel?.BeginSeek();
        ViewModel?.SeekPreview(ratio);
        RestartControlsTimer();
        e.Handled = true;
    }

    private void OnTimelinePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTimeline || MiniTimelineSlider.ActualWidth <= 0)
        {
            return;
        }

        var point = e.GetCurrentPoint(MiniTimelineSlider);
        var ratio = Math.Clamp(point.Position.X / MiniTimelineSlider.ActualWidth, 0.0, 1.0);
        MiniTimelineSlider.Value = ratio;
        ViewModel?.SeekPreview(ratio);
        RestartControlsTimer();
        e.Handled = true;
    }

    private void OnTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTimeline)
        {
            return;
        }

        _isDraggingTimeline = false;
        try
        {
            MiniTimelineSlider.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Best effort release.
        }

        if (MiniTimelineSlider.ActualWidth > 0)
        {
            var point = e.GetCurrentPoint(MiniTimelineSlider);
            var ratio = Math.Clamp(point.Position.X / MiniTimelineSlider.ActualWidth, 0.0, 1.0);
            MiniTimelineSlider.Value = ratio;
            ViewModel?.EndSeek(ratio);
        }
        else
        {
            ViewModel?.EndSeek(MiniTimelineSlider.Value);
        }

        RestartControlsTimer();
        e.Handled = true;
    }

    private void OnTimelinePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTimeline)
        {
            return;
        }

        _isDraggingTimeline = false;
        ViewModel?.EndSeek(MiniTimelineSlider.Value);
        RestartControlsTimer();
    }

    // ================= WINDOW ACTIONS =================

    private void OnRestoreClicked(object sender, RoutedEventArgs e) => RestoreRequested?.Invoke();

    private void OnCloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnMiniPlayerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // A double-click on the video restores the full player, which is what a floating video's window
        // is conventionally expected to do. Controls keep handling their own clicks.
        if (IsSourceInsideControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        RestoreRequested?.Invoke();
        e.Handled = true;
    }

    private bool IsSourceInsideControl(DependencyObject? element)
    {
        while (element != null && element != this)
        {
            if (element is Button or Slider or TextBox or ToggleButton or ItemsControl)
            {
                return true;
            }

            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel == null)
        {
            return;
        }

        // The mini player supports the same playback shortcuts as the normal player, plus Escape and
        // Shift+M to return to it. Keys that would open the full HUD's menus are intentionally absent,
        // because those menus do not exist here.
        switch (e.Key)
        {
            case VirtualKey.Escape:
                RestoreRequested?.Invoke();
                e.Handled = true;
                return;

            case VirtualKey.Space:
            case VirtualKey.K:
                viewModel.PlayPauseCommand.Execute(null);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.M:
                if (IsShiftDown())
                {
                    RestoreRequested?.Invoke();
                }
                else
                {
                    viewModel.ToggleMuteCommand.Execute(null);
                }

                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.Up:
                viewModel.StepVolume(5);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.Down:
                viewModel.StepVolume(-5);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.Left:
                viewModel.StepSeek(-5000);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.Right:
                viewModel.StepSeek(5000);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.J:
                viewModel.StepSeek(-10000);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case VirtualKey.L:
                viewModel.StepSeek(10000);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case (VirtualKey)187:
            case VirtualKey.Add:
                viewModel.StepSpeed(0.1f);
                RevealControls(animate: true);
                RestartControlsTimer();
                e.Handled = true;
                return;

            case (VirtualKey)189:
            case VirtualKey.Subtract:
                viewModel.StepSpeed(-0.1f);
                RevealControls(animate: true);
                RestartControlsTimer();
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