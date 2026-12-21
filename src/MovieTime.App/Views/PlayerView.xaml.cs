using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core.Playback;
using MovieTime.Core.Theme;
using Windows.System;
using Windows.UI;

namespace MovieTime.App.Views;

/// <summary>
/// Native hardware-accelerated video player view with Liquid Glass HUD.
/// </summary>
public sealed partial class PlayerView : UserControl
{
    private readonly DispatcherTimer _subtitleMenuCloseTimer;
    private PlayerViewModel? _subscribedViewModel;
    private VlcPlayerService? _playerServiceOverride;
    private bool _isSecondaryWindow;
    private bool _isUserDraggingSlider;
    private bool _isUserDraggingMinimalSlider;
    private bool _isUserDraggingVolumeSlider;
    private Windows.Foundation.Point? _lastMousePointerPosition;
    private readonly System.Collections.Generic.Dictionary<uint, Windows.Foundation.Point> _touchPoints = new();
    private readonly System.Collections.Generic.Dictionary<uint, Windows.Foundation.Point> _touchInitialPoints = new();
    private long _lastSeekGestureTime;
    private bool _isViewLoaded;
    private bool _isPlaybackWindowActive;
    private Storyboard? _minimalHudStoryboard;
    private Storyboard? _hudFeedbackStoryboard;
    private Storyboard? _audioMenuStoryboard;
    private Storyboard? _subtitleMenuStoryboard;
    private static readonly PlaybackCursorCoordinator<PlayerView> CursorCoordinator = new(SetNativeCursorVisible);
    private IntPtr _cursorWindowHandle;

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(PlayerViewModel),
            typeof(PlayerView),
            new PropertyMetadata(null, OnViewModelPropertyChanged));

    public PlayerViewModel? ViewModel
    {
        get => (PlayerViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public PlayerView()
    {
        this.InitializeComponent();
        if (this.Resources["HudBackdropBlurBrush"] is HudBackdropBlurBrush blurBrush)
        {
            blurBrush.Compositor = ElementCompositionPreview.GetElementVisual(PlayerRootGrid).Compositor;
        }

        _subtitleMenuCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(650)
        };
        _subtitleMenuCloseTimer.Tick += OnSubtitleMenuCloseTimerTick;

        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
        this.KeyDown += OnKeyDown;
        this.RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);

        // Observe pointer activity even when child Buttons or Sliders mark events handled
        this.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnPointerMoved),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnPointerPressed),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerCanceledEvent,
            new PointerEventHandler(OnPointerCanceled),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnPointerReleased),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnPointerCaptureLost),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnPointerWheelChanged),
            handledEventsToo: true);
        this.AddHandler(
            UIElement.PointerExitedEvent,
            new PointerEventHandler(OnPointerExited),
            handledEventsToo: true);

        // Register volume slider pointer handlers with handledEventsToo: true
        // so dragging or holding the volume thumb never causes premature HUD hiding
        VolumeSlider.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnVolumeSliderPointerPressed),
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnVolumeSliderPointerMoved),
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnVolumeSliderPointerReleased),
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnVolumeSliderPointerCaptureLost),
            handledEventsToo: true);

        // Register timeline pointer handlers with handledEventsToo: true
        // This ensures scrubbing and clicking are reliably captured even when internal Slider parts handle events
        TimelineSlider.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnTimelinePointerPressed),
            handledEventsToo: true);

        TimelineSlider.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnTimelinePointerMoved),
            handledEventsToo: true);

        TimelineSlider.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnTimelinePointerReleased),
            handledEventsToo: true);

        TimelineSlider.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnTimelinePointerCaptureLost),
            handledEventsToo: true);

        TimelineContainer.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnTimelinePointerPressed),
            handledEventsToo: true);

        // The Minimal HUD renders its own timeline, so it needs the same scrub handling
        // that the Classic timeline receives above.
        MinimalTimelineSlider.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnMinimalTimelinePointerPressed),
            handledEventsToo: true);
        MinimalTimelineSlider.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnMinimalTimelinePointerMoved),
            handledEventsToo: true);
        MinimalTimelineSlider.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnMinimalTimelinePointerReleased),
            handledEventsToo: true);
        MinimalTimelineSlider.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnMinimalTimelinePointerCaptureLost),
            handledEventsToo: true);
        MinimalTimelineContainer.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnMinimalTimelinePointerPressed),
            handledEventsToo: true);

        // The Minimal HUD has its own volume slider, so it needs the same drag protection
        // that keeps the HUD from hiding while the thumb is held.
        MinimalVolumeSlider.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnVolumeSliderPointerPressed),
            handledEventsToo: true);
        MinimalVolumeSlider.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnVolumeSliderPointerMoved),
            handledEventsToo: true);
        MinimalVolumeSlider.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnVolumeSliderPointerReleased),
            handledEventsToo: true);
        MinimalVolumeSlider.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(OnVolumeSliderPointerCaptureLost),
            handledEventsToo: true);
    }

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PlayerView view)
        {
            view.DetachViewModelEvents();
            view.ResetTransientVisuals();
            view.DataContext = e.NewValue;
            if (e.NewValue is PlayerViewModel nextVm)
            {
                view.AttachViewModelEvents(nextVm);
                view.ApplyHudAppearance(nextVm.HudAppearance);
                if (view._isViewLoaded)
                {
                    view.UpdateMinimalHudVisibility(nextVm.IsMinimalHudVisible, animate: true);
                }
                view.SyncTransientOverlays(nextVm);
            }
            if (view.Visibility == Visibility.Visible)
            {
                view.ResetInactivityTimer();
            }
            view.SynchronizeMouseCursor();
        }
    }

    private void AttachViewModelEvents(PlayerViewModel viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel))
        {
            return;
        }

        DetachViewModelEvents();
        _subscribedViewModel = viewModel;
        _subscribedViewModel.PropertyChanged += OnSubscribedViewModelPropertyChanged;
    }

    private void DetachViewModelEvents()
    {
        RestoreMouseCursor();
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged -= OnSubscribedViewModelPropertyChanged;
            _subscribedViewModel = null;
        }
    }

    private void OnSubscribedViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PlayerViewModel vm)
        {
            return;
        }

        bool hudVisibilityChanged = string.Equals(
            e.PropertyName,
            nameof(PlayerViewModel.IsControlsVisible),
            StringComparison.Ordinal);
        bool fullscreenChanged = string.Equals(
            e.PropertyName,
            nameof(PlayerViewModel.IsFullscreen),
            StringComparison.Ordinal);
        if (hudVisibilityChanged || fullscreenChanged)
        {
            void SynchronizeCursor()
            {
                if (fullscreenChanged && !vm.IsFullscreen)
                {
                    RestoreMouseCursor();
                }
                else
                {
                    SynchronizeMouseCursor();
                }
            }

            if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(SynchronizeCursor);
            }
            else
            {
                SynchronizeCursor();
            }
        }

        if (string.Equals(e.PropertyName, nameof(PlayerViewModel.HudAppearance), StringComparison.Ordinal))
        {
            if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(() => ApplyHudAppearance(vm.HudAppearance));
            }
            else
            {
                ApplyHudAppearance(vm.HudAppearance);
            }
        }

        if (string.Equals(e.PropertyName, nameof(PlayerViewModel.IsHudFeedbackVisible), StringComparison.Ordinal))
        {
            void UpdateFeedback()
            {
                UpdateHudFeedbackAnimation(vm.IsHudFeedbackVisible);
            }

            if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(UpdateFeedback);
            }
            else
            {
                UpdateFeedback();
            }
        }

        if (string.Equals(e.PropertyName, nameof(PlayerViewModel.IsAudioMenuOpen), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(PlayerViewModel.IsSubtitleMenuOpen), StringComparison.Ordinal))
        {
            void UpdateMenus()
            {
                UpdateTrackMenuAnimation(AudioMenuPanel, vm.IsAudioMenuOpen, isAudioMenu: true);
                UpdateTrackMenuAnimation(SubtitleMenuPanel, vm.IsSubtitleMenuOpen, isAudioMenu: false);
            }

            if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(UpdateMenus);
            }
            else
            {
                UpdateMenus();
            }
        }

        if (string.Equals(e.PropertyName, nameof(PlayerViewModel.IsMinimalHudVisible), StringComparison.Ordinal))
        {
            void UpdateMinimalHud()
            {
                UpdateMinimalHudVisibility(vm.IsMinimalHudVisible, animate: _isViewLoaded);
            }

            if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(UpdateMinimalHud);
            }
            else
            {
                UpdateMinimalHud();
            }
        }
    }

    /// <summary>
    /// Gives the audio and subtitle menus the same subtle entrance motion as the HUD: a short fade
    /// with a small upward rise. Collapsed panels are not animated, so nothing runs while they are closed.
    /// </summary>
    private void UpdateTrackMenuAnimation(Border? panel, bool isOpen, bool isAudioMenu)
    {
        if (panel == null)
        {
            return;
        }

        if (panel.RenderTransform is not CompositeTransform transform)
        {
            transform = new CompositeTransform();
            panel.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1.0);
            panel.RenderTransform = transform;
        }

        var previousStoryboard = isAudioMenu ? _audioMenuStoryboard : _subtitleMenuStoryboard;
        SetMenuStoryboard(isAudioMenu, null);
        previousStoryboard?.Stop();

        ApplyTrackMenuAppearance(panel);

        if (isOpen)
        {
            if (panel.Visibility == Visibility.Visible &&
                panel.Opacity >= 0.999 &&
                Math.Abs(transform.TranslateY) < 0.001)
            {
                panel.IsHitTestVisible = true;
                return;
            }

            if (panel.Visibility == Visibility.Collapsed)
            {
                panel.Opacity = 0;
                transform.TranslateY = 8;
                panel.Visibility = Visibility.Visible;
            }
            panel.IsHitTestVisible = true;
        }
        else
        {
            panel.IsHitTestVisible = false;
            if (panel.Visibility == Visibility.Collapsed)
            {
                panel.Opacity = 0;
                transform.TranslateY = 8;
                return;
            }
        }

        var storyboard = new Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(isOpen ? 170 : 140));
        var easing = new CubicEase { EasingMode = isOpen ? EasingMode.EaseOut : EasingMode.EaseIn };

        var opacityAnimation = new DoubleAnimation
        {
            From = panel.Opacity,
            To = isOpen ? 1 : 0,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacityAnimation, panel);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
        storyboard.Children.Add(opacityAnimation);

        var translateAnimation = new DoubleAnimation
        {
            From = transform.TranslateY,
            To = isOpen ? 0 : 8,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(translateAnimation, transform);
        Storyboard.SetTargetProperty(translateAnimation, "TranslateY");
        storyboard.Children.Add(translateAnimation);

        SetMenuStoryboard(isAudioMenu, storyboard);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(isAudioMenu ? _audioMenuStoryboard : _subtitleMenuStoryboard, storyboard))
            {
                return;
            }

            SetMenuStoryboard(isAudioMenu, null);
            if (isOpen)
            {
                panel.Opacity = 1;
                transform.TranslateY = 0;
                panel.IsHitTestVisible = true;
            }
            else
            {
                panel.Opacity = 0;
                transform.TranslateY = 8;
                panel.Visibility = Visibility.Collapsed;
            }
        };
        storyboard.Begin();
    }

    private void SetMenuStoryboard(bool isAudioMenu, Storyboard? storyboard)
    {
        if (isAudioMenu)
        {
            _audioMenuStoryboard = storyboard;
        }
        else
        {
            _subtitleMenuStoryboard = storyboard;
        }
    }

    /// <summary>
    /// Matches track-menu surfaces and their action buttons to the active HUD appearance.
    /// </summary>
    private void ApplyTrackMenuAppearance(Border? panel)
    {
        if (panel == null)
        {
            return;
        }

        var appearance = ViewModel?.HudAppearance ?? PlayerHudAppearanceHelper.Default;
        panel.Background = appearance == PlayerHudAppearance.Transparent
            ? this.Resources["LiquidGlassFlyoutSurfaceBrush"] as Brush
            : GetHudSurfaceBrush(appearance);
        panel.BorderBrush = GetHudBorderBrush(appearance);
        ApplyTrackMenuSurfaceButtons(panel, appearance);
    }

    private Brush? GetHudSurfaceBrush(PlayerHudAppearance appearance) => appearance switch
    {
        PlayerHudAppearance.Transparent => this.Resources["LiquidGlassSurfaceBrush"] as Brush,
        PlayerHudAppearance.Blur => this.Resources["HudBackdropBlurBrush"] as Brush,
        _ => this.Resources["HudTintedPillBrush"] as Brush
    };

    private Brush? GetHudBorderBrush(PlayerHudAppearance appearance) => appearance switch
    {
        PlayerHudAppearance.Transparent => this.Resources["LiquidGlassBorderBrush"] as Brush,
        PlayerHudAppearance.Blur => this.Resources["HudBlurBorderBrush"] as Brush,
        _ => this.Resources["HudTintedPillBorderBrush"] as Brush
    };

    private void ApplyTrackMenuSurfaceButtons(DependencyObject root, PlayerHudAppearance appearance)
    {
        var buttonSurface = appearance == PlayerHudAppearance.Blur
            ? GetHudSurfaceBrush(appearance)
            : this.Resources["LiquidGlassSurfaceBrush"] as Brush;
        var buttonBorder = appearance == PlayerHudAppearance.Blur
            ? GetHudBorderBrush(appearance)
            : this.Resources["LiquidGlassBorderBrush"] as Brush;

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button && string.Equals(button.Tag as string, "HudSurface", StringComparison.Ordinal))
            {
                button.Background = buttonSurface;
                button.BorderBrush = buttonBorder;
            }

            ApplyTrackMenuSurfaceButtons(child, appearance);
        }
    }

    private void SyncTransientOverlays(PlayerViewModel? vm)
    {
        SyncTrackMenus(vm);
        UpdateHudFeedbackAnimation(vm?.IsHudFeedbackVisible == true);
    }

    private void SyncTrackMenus(PlayerViewModel? vm)
    {
        UpdateTrackMenuAnimation(AudioMenuPanel, vm?.IsAudioMenuOpen == true, isAudioMenu: true);
        UpdateTrackMenuAnimation(SubtitleMenuPanel, vm?.IsSubtitleMenuOpen == true, isAudioMenu: false);
    }

    private void ResetTransientVisuals()
    {
        _hudFeedbackStoryboard?.Stop();
        _hudFeedbackStoryboard = null;
        _audioMenuStoryboard?.Stop();
        _audioMenuStoryboard = null;
        _subtitleMenuStoryboard?.Stop();
        _subtitleMenuStoryboard = null;

        if (HudFeedbackIndicator != null)
        {
            HudFeedbackIndicator.Opacity = 0;
            HudFeedbackIndicator.Visibility = Visibility.Collapsed;
        }
        if (HudFeedbackTransform != null)
        {
            HudFeedbackTransform.ScaleX = 0.92;
            HudFeedbackTransform.ScaleY = 0.92;
            HudFeedbackTransform.TranslateY = 6;
        }
        ResetMenuPanel(AudioMenuPanel);
        ResetMenuPanel(SubtitleMenuPanel);
    }

    private static void ResetMenuPanel(Border? panel)
    {
        if (panel == null)
        {
            return;
        }

        panel.Opacity = 0;
        panel.IsHitTestVisible = false;
        panel.Visibility = Visibility.Collapsed;
        if (panel.RenderTransform is CompositeTransform transform)
        {
            transform.TranslateY = 8;
        }
    }

    /// <summary>
    /// Animates the compact keyboard-feedback indicator: a short scale/opacity entrance and a
    /// fade with a slight downward drift on dismissal. Only driven by state changes, so nothing
    /// animates while the indicator is hidden.
    /// </summary>
    private void UpdateHudFeedbackAnimation(bool isVisible)
    {
        if (HudFeedbackIndicator == null || HudFeedbackTransform == null)
        {
            return;
        }

        var previousStoryboard = _hudFeedbackStoryboard;
        _hudFeedbackStoryboard = null;
        previousStoryboard?.Stop();

        // Keep the indicator's own HUD appearance consistent with the active theme
        ApplyFeedbackAppearance();

        if (isVisible)
        {
            if (HudFeedbackIndicator.Visibility == Visibility.Collapsed)
            {
                HudFeedbackIndicator.Opacity = 0;
                HudFeedbackTransform.ScaleX = 0.92;
                HudFeedbackTransform.ScaleY = 0.92;
                HudFeedbackTransform.TranslateY = 6;
                HudFeedbackIndicator.Visibility = Visibility.Visible;
            }
        }
        else if (HudFeedbackIndicator.Visibility == Visibility.Collapsed)
        {
            return;
        }

        var storyboard = new Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(isVisible ? 160 : 180));
        var easing = new CubicEase { EasingMode = isVisible ? EasingMode.EaseOut : EasingMode.EaseIn };

        double targetOpacity = isVisible ? 1 : 0;
        double targetScale = isVisible ? 1 : 0.96;
        double targetTranslate = isVisible ? 0 : 4;

        var opacityAnimation = new DoubleAnimation
        {
            From = HudFeedbackIndicator.Opacity,
            To = targetOpacity,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacityAnimation, HudFeedbackIndicator);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
        storyboard.Children.Add(opacityAnimation);

        var scaleXAnimation = new DoubleAnimation
        {
            From = HudFeedbackTransform.ScaleX,
            To = targetScale,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(scaleXAnimation, HudFeedbackTransform);
        Storyboard.SetTargetProperty(scaleXAnimation, "ScaleX");
        storyboard.Children.Add(scaleXAnimation);

        var scaleYAnimation = new DoubleAnimation
        {
            From = HudFeedbackTransform.ScaleY,
            To = targetScale,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(scaleYAnimation, HudFeedbackTransform);
        Storyboard.SetTargetProperty(scaleYAnimation, "ScaleY");
        storyboard.Children.Add(scaleYAnimation);

        var translateAnimation = new DoubleAnimation
        {
            From = HudFeedbackTransform.TranslateY,
            To = targetTranslate,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(translateAnimation, HudFeedbackTransform);
        Storyboard.SetTargetProperty(translateAnimation, "TranslateY");
        storyboard.Children.Add(translateAnimation);

        _hudFeedbackStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_hudFeedbackStoryboard, storyboard))
            {
                return;
            }

            _hudFeedbackStoryboard = null;
            if (isVisible)
            {
                HudFeedbackIndicator.Opacity = 1;
                HudFeedbackTransform.ScaleX = 1;
                HudFeedbackTransform.ScaleY = 1;
                HudFeedbackTransform.TranslateY = 0;
            }
            else
            {
                HudFeedbackIndicator.Opacity = 0;
                HudFeedbackTransform.ScaleX = 0.92;
                HudFeedbackTransform.ScaleY = 0.92;
                HudFeedbackTransform.TranslateY = 6;
                HudFeedbackIndicator.Visibility = Visibility.Collapsed;
            }
        };
        storyboard.Begin();
    }

    /// <summary>
    /// Matches the feedback indicator surface to the active HUD appearance so it never reads as a
    /// third, unrelated style.
    /// </summary>
    private void ApplyFeedbackAppearance()
    {
        if (HudFeedbackIndicator == null)
        {
            return;
        }

        var appearance = ViewModel?.HudAppearance ?? PlayerHudAppearanceHelper.Default;
        HudFeedbackIndicator.Background = GetHudSurfaceBrush(appearance);
        HudFeedbackIndicator.BorderBrush = GetHudBorderBrush(appearance);
    }

    private void ApplyHudAppearance(PlayerHudAppearance appearance)
    {
        if (PlayPauseSurfaceBorder == null || VolumeControlBorder == null)
        {
            return;
        }

        appearance = PlayerHudAppearanceHelper.Sanitize(appearance);
        bool isGlass = appearance == PlayerHudAppearance.Transparent;
        bool isBlur = appearance == PlayerHudAppearance.Blur;
        var transparentBrush = this.Resources["HudTransparentBrush"] as Brush ?? new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        if (isGlass)
        {
            // Preserve River's original Glass surfaces and vignette values exactly.
            var origSurface = this.Resources["LiquidGlassSurfaceBrush"] as Brush;
            var origBorder = this.Resources["LiquidGlassBorderBrush"] as Brush;
            var borderOne = new Thickness(1);

            foreach (var pill in new[]
            {
                VolumeControlBorder, SpeedControlBorder,
                InfoButtonBorder, InSightButtonBorder, ContinueWatchingButtonBorder, HudAppearanceButtonBorder,
                PreviousPlaylistBorder, SeekBackwardBorder, SeekForwardBorder, NextPlaylistBorder,
                SubtitleButtonBorder, AudioButtonBorder, FullscreenButtonBorder, NextEpisodeBorder
            })
            {
                if (pill == null) continue;
                pill.Background = origSurface;
                pill.BorderBrush = origBorder;
                pill.BorderThickness = borderOne;
            }

            PlayPauseSurfaceBorder.Background = origSurface;
            PlayPauseSurfaceBorder.BorderBrush = origBorder;
            PlayPauseSurfaceBorder.BorderThickness = new Thickness(1.5);
            if (PlayPauseChromaticRim != null)
            {
                PlayPauseChromaticRim.Visibility = Visibility.Visible;
            }

            TopScrimStop0.Color = Color.FromArgb(0xB0, 0x02, 0x02, 0x04);
            BottomScrimStop1.Color = Color.FromArgb(0x20, 0x04, 0x04, 0x08);
            BottomScrimStop2.Color = Color.FromArgb(0x85, 0x03, 0x03, 0x06);
            BottomScrimStop3.Color = Color.FromArgb(0xE6, 0x02, 0x02, 0x04);
        }
        else if (isBlur)
        {
            var blurSurface = this.Resources["HudBackdropBlurBrush"] as Brush;
            var blurBorder = this.Resources["HudBlurBorderBrush"] as Brush;
            var borderOne = new Thickness(1);

            foreach (var surface in new[]
            {
                VolumeControlBorder, SpeedControlBorder,
                InfoButtonBorder, InSightButtonBorder, ContinueWatchingButtonBorder, HudAppearanceButtonBorder,
                PreviousPlaylistBorder, SeekBackwardBorder, SeekForwardBorder, NextPlaylistBorder,
                SubtitleButtonBorder, AudioButtonBorder, FullscreenButtonBorder, NextEpisodeBorder
            })
            {
                if (surface == null) continue;
                surface.Background = blurSurface;
                surface.BorderBrush = blurBorder;
                surface.BorderThickness = borderOne;
            }

            PlayPauseSurfaceBorder.Background = blurSurface;
            PlayPauseSurfaceBorder.BorderBrush = blurBorder;
            PlayPauseSurfaceBorder.BorderThickness = new Thickness(1.5);
            if (PlayPauseChromaticRim != null)
            {
                PlayPauseChromaticRim.Visibility = Visibility.Collapsed;
            }

            TopScrimStop0.Color = Color.FromArgb(0xB0, 0x02, 0x02, 0x04);
            BottomScrimStop1.Color = Color.FromArgb(0x20, 0x04, 0x04, 0x08);
            BottomScrimStop2.Color = Color.FromArgb(0x85, 0x03, 0x03, 0x06);
            BottomScrimStop3.Color = Color.FromArgb(0xE6, 0x02, 0x02, 0x04);
        }
        else
        {
            // Tinted mode keeps the exact same layout with minimal unringed icons and subtle dark tint.
            var pillTint = this.Resources["HudTintedPillBrush"] as Brush;
            var pillBorder = this.Resources["HudTintedPillBorderBrush"] as Brush;
            var iconTint = this.Resources["HudTintedIconCircleBrush"] as Brush;
            var borderOne = new Thickness(1);
            var borderZero = new Thickness(0);

            foreach (var pill in new[]
            {
                VolumeControlBorder, SpeedControlBorder,
                InfoButtonBorder, InSightButtonBorder, ContinueWatchingButtonBorder, HudAppearanceButtonBorder,
                NextEpisodeBorder
            })
            {
                if (pill == null) continue;
                pill.Background = pillTint;
                pill.BorderBrush = pillBorder;
                pill.BorderThickness = borderOne;
            }

            foreach (var iconCircle in new[]
            {
                PreviousPlaylistBorder, SeekBackwardBorder, SeekForwardBorder, NextPlaylistBorder,
                SubtitleButtonBorder, AudioButtonBorder, FullscreenButtonBorder
            })
            {
                if (iconCircle == null) continue;
                iconCircle.Background = iconTint;
                iconCircle.BorderBrush = transparentBrush;
                iconCircle.BorderThickness = borderZero;
            }

            PlayPauseSurfaceBorder.Background = this.Resources["HudTintedPlayBrush"] as Brush;
            PlayPauseSurfaceBorder.BorderBrush = this.Resources["HudTintedPlayBorderBrush"] as Brush;
            PlayPauseSurfaceBorder.BorderThickness = borderOne;
            if (PlayPauseChromaticRim != null)
            {
                PlayPauseChromaticRim.Visibility = Visibility.Collapsed;
            }

            TopScrimStop0.Color = Color.FromArgb(0xBC, 0x02, 0x02, 0x06);
            BottomScrimStop1.Color = Color.FromArgb(0x2A, 0x03, 0x03, 0x08);
            BottomScrimStop2.Color = Color.FromArgb(0x8E, 0x02, 0x02, 0x06);
            BottomScrimStop3.Color = Color.FromArgb(0xEB, 0x02, 0x02, 0x05);
        }

        if (MinimalHudCapsuleBorder != null)
        {
            MinimalHudCapsuleBorder.Background = GetHudSurfaceBrush(appearance);
            MinimalHudCapsuleBorder.BorderBrush = GetHudBorderBrush(appearance);
        }

        if (TimelineBlurSurface != null)
        {
            TimelineBlurSurface.Visibility = isBlur ? Visibility.Visible : Visibility.Collapsed;
        }
        if (MinimalTimelineBlurSurface != null)
        {
            MinimalTimelineBlurSurface.Visibility = isBlur ? Visibility.Visible : Visibility.Collapsed;
        }

        if (InfoPanel != null)
        {
            InfoPanel.Background = isBlur
                ? GetHudSurfaceBrush(appearance)
                : this.Resources["LiquidGlassFlyoutSurfaceBrush"] as Brush;
            InfoPanel.BorderBrush = isBlur
                ? GetHudBorderBrush(appearance)
                : this.Resources["LiquidGlassBorderBrush"] as Brush;
        }

        ApplyTrackMenuAppearance(AudioMenuPanel);
        ApplyTrackMenuAppearance(SubtitleMenuPanel);
        ApplyFeedbackAppearance();
    }

    private void UpdateMinimalHudVisibility(bool isVisible, bool animate)
    {
        if (MinimalHudRoot == null || MinimalHudTransform == null)
        {
            return;
        }

        double currentOpacity = MinimalHudRoot.Opacity;
        double currentTranslateY = MinimalHudTransform.TranslateY;
        var previousStoryboard = _minimalHudStoryboard;
        _minimalHudStoryboard = null;
        previousStoryboard?.Stop();
        MinimalHudRoot.Opacity = currentOpacity;
        MinimalHudTransform.TranslateY = currentTranslateY;

        if (isVisible)
        {
            if (MinimalHudRoot.Visibility == Visibility.Collapsed)
            {
                MinimalHudRoot.Opacity = 0;
                MinimalHudTransform.TranslateY = 18;
            }

            MinimalHudRoot.Visibility = Visibility.Visible;
            MinimalHudRoot.IsHitTestVisible = true;
        }
        else
        {
            MinimalHudRoot.IsHitTestVisible = false;
            if (MinimalHudRoot.Visibility == Visibility.Collapsed)
            {
                return;
            }
        }

        if (!animate)
        {
            MinimalHudRoot.Opacity = isVisible ? 1 : 0;
            MinimalHudTransform.TranslateY = isVisible ? 0 : 18;
            MinimalHudRoot.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var storyboard = new Storyboard();
        var easing = new CubicEase
        {
            EasingMode = isVisible ? EasingMode.EaseOut : EasingMode.EaseIn
        };
        var duration = new Duration(TimeSpan.FromMilliseconds(isVisible ? 220 : 170));
        var opacityAnimation = new DoubleAnimation
        {
            From = MinimalHudRoot.Opacity,
            To = isVisible ? 1 : 0,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacityAnimation, MinimalHudRoot);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
        storyboard.Children.Add(opacityAnimation);

        var translateAnimation = new DoubleAnimation
        {
            From = MinimalHudTransform.TranslateY,
            To = isVisible ? 0 : 18,
            Duration = duration,
            EasingFunction = easing
        };
        Storyboard.SetTarget(translateAnimation, MinimalHudTransform);
        Storyboard.SetTargetProperty(translateAnimation, "TranslateY");
        storyboard.Children.Add(translateAnimation);

        _minimalHudStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_minimalHudStoryboard, storyboard))
            {
                return;
            }

            _minimalHudStoryboard = null;
            if (ViewModel?.IsMinimalHudVisible != isVisible)
            {
                return;
            }

            storyboard.Stop();
            MinimalHudRoot.Opacity = isVisible ? 1 : 0;
            MinimalHudTransform.TranslateY = isVisible ? 0 : 18;
            if (!isVisible)
            {
                MinimalHudRoot.Visibility = Visibility.Collapsed;
            }
        };
        storyboard.Begin();
    }

    /// <summary>
    /// Supplies an isolated VLC player service when this view belongs to a secondary window.
    /// </summary>
    public void UsePlayerService(VlcPlayerService playerService)
    {
        _playerServiceOverride = playerService ?? throw new ArgumentNullException(nameof(playerService));
    }

    /// <summary>
    /// Removes the Back and Home controls from an independent playback window. Those windows do not
    /// navigate the main window, so the controls are collapsed rather than left non-functional.
    /// </summary>
    public void UseSecondaryWindowLayout()
    {
        _isSecondaryWindow = true;
        BackButton.Visibility = Visibility.Collapsed;
        HomeButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Connects the native VideoView swapchain surface to the VLC player service.
    /// </summary>
    public void EnsureVideoSurfaceAttached()
    {
        try
        {
            var vlcService = _playerServiceOverride
                ?? App.Current.Services.GetService<IVlcPlayerService>() as VlcPlayerService;
            vlcService?.AttachVideoView(LibVlcVideoView);
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "Failed to attach VideoView in PlayerView: {Message}", ex.Message);
        }
    }

    private void OnSubtitleTrackItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PlayerTrackInfo track })
        {
            ViewModel?.SelectSubtitleTrackCommand.Execute(track);
        }
    }

    private void OnAudioTrackItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PlayerTrackInfo track })
        {
            ViewModel?.SelectAudioTrackCommand.Execute(track);
        }
    }

    private void OnAudioDelayMinusClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.AdjustAudioDelayCommand.Execute(-100L);
    }

    private void OnAudioDelayPlusClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.AdjustAudioDelayCommand.Execute(100L);
    }

    private void OnAudioDelayResetClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.ResetAudioDelayCommand.Execute(null);
    }

    private void OnUseGlobalHudAppearanceClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetHudAppearanceOverride(null);
    }

    private void OnSetTintedHudAppearanceClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetHudAppearanceOverride(PlayerHudAppearance.Tinted);
    }

    private void OnSetTransparentHudAppearanceClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetHudAppearanceOverride(PlayerHudAppearance.Transparent);
    }

    private void OnSetBlurHudAppearanceClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetHudAppearanceOverride(PlayerHudAppearance.Blur);
    }

    private void OnSubtitleSizeSmallClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleFontSizeCommand.Execute(SubtitleFontSize.Small);
    }

    private void OnSubtitleSizeMediumClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleFontSizeCommand.Execute(SubtitleFontSize.Medium);
    }

    private void OnSubtitleSizeLargeClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleFontSizeCommand.Execute(SubtitleFontSize.Large);
    }

    private void OnSubtitleSizeExtraLargeClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleFontSizeCommand.Execute(SubtitleFontSize.ExtraLarge);
    }

    private void OnSubtitleColorWhiteClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleColorCommand.Execute(SubtitleColor.White);
    }

    private void OnSubtitleColorYellowClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleColorCommand.Execute(SubtitleColor.Yellow);
    }

    private void OnSubtitleColorCyanClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleColorCommand.Execute(SubtitleColor.Cyan);
    }

    private void OnSubtitleColorGreenClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleColorCommand.Execute(SubtitleColor.Green);
    }

    private void OnSubtitleOutlineOffClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleOutlineCommand.Execute(SubtitleOutline.Off);
    }

    private void OnSubtitleOutlineThinClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleOutlineCommand.Execute(SubtitleOutline.Thin);
    }

    private void OnSubtitleOutlineMediumClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleOutlineCommand.Execute(SubtitleOutline.Medium);
    }

    private void OnSubtitleOutlineThickClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleOutlineCommand.Execute(SubtitleOutline.Thick);
    }

    private void OnSubtitleBgOffClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleBackgroundCommand.Execute(SubtitleBackground.Off);
    }

    private void OnSubtitleBgSubtleClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleBackgroundCommand.Execute(SubtitleBackground.Subtle);
    }

    private void OnSubtitleBgDarkClicked(object sender, RoutedEventArgs e)
    {
        ViewModel?.SetSubtitleBackgroundCommand.Execute(SubtitleBackground.Dark);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = true;
        if (ViewModel != null)
        {
            AttachViewModelEvents(ViewModel);
            ApplyHudAppearance(ViewModel.HudAppearance);
            UpdateMinimalHudVisibility(ViewModel.IsMinimalHudVisible, animate: true);
            SyncTransientOverlays(ViewModel);
        }
        else
        {
            UpdateMinimalHudVisibility(false, animate: false);
            SyncTransientOverlays(null);
        }

        if (this.Visibility == Visibility.Visible)
        {
            EnsureVideoSurfaceAttached();
            _lastMousePointerPosition = null;
            ResetInactivityTimer();
            this.Focus(FocusState.Programmatic);
        }

        SynchronizeMouseCursor();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = false;
        DetachViewModelEvents();
        _isUserDraggingSlider = false;
        _isUserDraggingVolumeSlider = false;
        _lastMousePointerPosition = null;
        ViewModel?.StopHudInactivityTimer();
        ViewModel?.HideHudFeedback(immediate: true);
        ResetTransientVisuals();
        _subtitleMenuCloseTimer.Stop();
        UpdateMinimalHudVisibility(false, animate: false);
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (this.Visibility == Visibility.Visible)
        {
            if (ViewModel != null)
            {
                AttachViewModelEvents(ViewModel);
                ApplyHudAppearance(ViewModel.HudAppearance);
            }
            _lastMousePointerPosition = null;
            ResetInactivityTimer();
            if (ViewModel?.IsMinimalHudVisible == true && MinimalHudRoot.Visibility == Visibility.Collapsed)
            {
                UpdateMinimalHudVisibility(true, animate: true);
            }
            SyncTransientOverlays(ViewModel);
            SynchronizeMouseCursor();
        }
        else
        {
            _isUserDraggingSlider = false;
            _isUserDraggingVolumeSlider = false;
            _lastMousePointerPosition = null;
            RestoreMouseCursor();
            ViewModel?.StopHudInactivityTimer();
            ViewModel?.HideHudFeedback(immediate: true);
            ResetTransientVisuals();
            _subtitleMenuCloseTimer.Stop();
            UpdateMinimalHudVisibility(false, animate: false);
        }
    }

    /// <summary>
    /// Updates whether this player view's top-level window is active so cursor hiding never leaks
    /// into another window or the desktop.
    /// </summary>
    public void SetPlaybackWindowActive(bool isActive)
    {
        _isPlaybackWindowActive = isActive;
        SynchronizeMouseCursor();
    }

    /// <summary>
    /// Programmatically sets focus to PlayerView to ensure keyboard shortcuts work immediately in windowed mode.
    /// </summary>
    public void FocusForPlayback()
    {
        this.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Handles keyboard shortcut forwarding from the window or parent views.
    /// </summary>
    public void HandlePlaybackKey(KeyRoutedEventArgs e)
    {
        OnKeyDown(this, e);
    }

    private void OnHudPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch &&
            ViewModel?.IsControlsVisible == true)
        {
            ResetInactivityTimer();
        }
    }

    private void OnHudPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // Do not re-show controls on PointerExited so auto-hiding the HUD
        // cannot trigger a collapse-induced PointerExited flicker loop.
    }

    private void OnSubtitleMenuPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _subtitleMenuCloseTimer.Stop();
    }

    private void OnSubtitleMenuPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel?.IsSubtitleMenuOpen == true)
        {
            _subtitleMenuCloseTimer.Stop();
            _subtitleMenuCloseTimer.Start();
        }
    }

    private void OnSubtitleMenuCloseTimerTick(object? sender, object e)
    {
        _subtitleMenuCloseTimer.Stop();
        if (ViewModel != null && ViewModel.IsSubtitleMenuOpen)
        {
            ViewModel.IsSubtitleMenuOpen = false;
        }
    }

    private void OnPlayerRootDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel == null) return;

        // If double click originated inside interactive controls or flyout panels, ignore
        var element = e.OriginalSource as DependencyObject;
        while (element != null && element != this && element != PlayerRootGrid)
        {
            if (element is Button || element is Slider || element is TextBox ||
                element is ToggleButton || element is ItemsControl ||
                element == VolumeControlBorder || element == SpeedControlBorder ||
                element == TimelineContainer ||
                element == SubtitleMenuPanel || element == AudioMenuPanel ||
                element == InfoPanel)
            {
                return;
            }
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }

        ViewModel.ToggleFullscreenCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (this.Visibility != Visibility.Visible)
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            if (!e.Handled && !_isUserDraggingSlider && !_isUserDraggingVolumeSlider)
            {
                var pt = e.GetCurrentPoint(this).Position;
                _touchPoints[e.Pointer.PointerId] = pt;
                _touchInitialPoints[e.Pointer.PointerId] = pt;

                if (_touchPoints.Count == 1)
                {
                    ResetInactivityTimer();
                }
            }
            else
            {
                ResetInactivityTimer();
            }
        }
        else
        {
            _lastMousePointerPosition = e.GetCurrentPoint(this).Position;
            ResetInactivityTimer();
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (this.Visibility != Visibility.Visible)
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            if (!e.Handled && !_isUserDraggingSlider && !_isUserDraggingVolumeSlider &&
                _touchPoints.ContainsKey(e.Pointer.PointerId))
            {
                var currentPt = e.GetCurrentPoint(this).Position;
                _touchPoints[e.Pointer.PointerId] = currentPt;

                if (_touchPoints.Count == 2)
                {
                    var pts = System.Linq.Enumerable.ToList(_touchPoints.Values);
                    var initPts = System.Linq.Enumerable.ToList(_touchInitialPoints.Values);
                    if (pts.Count == 2 && initPts.Count == 2)
                    {
                        double deltaX = ((pts[0].X - initPts[0].X) + (pts[1].X - initPts[1].X)) / 2.0;
                        double deltaY = ((pts[0].Y - initPts[0].Y) + (pts[1].Y - initPts[1].Y)) / 2.0;

                        // Vertical gesture: Volume adjustment (Up = Increase, Down = Decrease)
                        if (Math.Abs(deltaY) > Math.Abs(deltaX) && Math.Abs(deltaY) > 20)
                        {
                            int volStep = (int)(-deltaY / 15.0);
                            if (volStep != 0 && ViewModel != null)
                            {
                                ViewModel.SetVolume(ViewModel.Volume + (volStep * 2));

                                var keys = System.Linq.Enumerable.ToList(_touchInitialPoints.Keys);
                                foreach (var k in keys)
                                {
                                    if (_touchPoints.TryGetValue(k, out var curr))
                                    {
                                        _touchInitialPoints[k] = curr;
                                    }
                                }
                            }
                            e.Handled = true;
                            return;
                        }
                        // Horizontal gesture: Seek ±10s (Right = Forward, Left = Backward)
                        else if (Math.Abs(deltaX) > Math.Abs(deltaY) && Math.Abs(deltaX) > 60)
                        {
                            long now = Environment.TickCount64;
                            if (now - _lastSeekGestureTime > 400 && ViewModel != null)
                            {
                                _lastSeekGestureTime = now;
                                if (deltaX > 0)
                                {
                                    ViewModel.SeekForwardCommand.Execute(null);
                                }
                                else
                                {
                                    ViewModel.SeekBackwardCommand.Execute(null);
                                }

                                var keys = System.Linq.Enumerable.ToList(_touchInitialPoints.Keys);
                                foreach (var k in keys)
                                {
                                    if (_touchPoints.TryGetValue(k, out var curr))
                                    {
                                        _touchInitialPoints[k] = curr;
                                    }
                                }
                            }
                            e.Handled = true;
                            return;
                        }
                    }
                }
            }
        }
        else
        {
            var currentPos = e.GetCurrentPoint(this).Position;
            if (_lastMousePointerPosition is { } lastPos &&
                Math.Abs(currentPos.X - lastPos.X) < 0.5 &&
                Math.Abs(currentPos.Y - lastPos.Y) < 0.5)
            {
                return;
            }

            _lastMousePointerPosition = currentPos;
            ResetInactivityTimer();
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        ResetInactivityTimer();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // A child element can report an exit while the pointer is still over the player, so only
        // reveal the cursor once the pointer has actually left the client area.
        if (!IsCursorInsideClientArea())
        {
            RestoreMouseCursor();
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _touchPoints.Remove(e.Pointer.PointerId);
        _touchInitialPoints.Remove(e.Pointer.PointerId);
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _touchPoints.Remove(e.Pointer.PointerId);
        _touchInitialPoints.Remove(e.Pointer.PointerId);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _touchPoints.Remove(e.Pointer.PointerId);
        _touchInitialPoints.Remove(e.Pointer.PointerId);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Guard: Do not intercept keyboard shortcuts if user is typing in a text input control
        var focused = FocusManager.GetFocusedElement(this.XamlRoot);
        if (focused is TextBox || focused is AutoSuggestBox || focused is PasswordBox || focused is RichEditBox)
        {
            return;
        }

        var vm = ViewModel;
        if (vm == null) return;

        // Routine adjustments report through the compact indicator instead of the full HUD, so the
        // HUD inactivity timer is only touched by keys that genuinely change what the HUD shows.
        switch (e.Key)
        {
            case VirtualKey.Up:
                vm.StepVolume(5);
                e.Handled = true;
                return;

            case VirtualKey.Down:
                vm.StepVolume(-5);
                e.Handled = true;
                return;

            case VirtualKey.J:
                vm.StepSeek(-10000);
                e.Handled = true;
                return;

            case VirtualKey.L:
                vm.StepSeek(10000);
                e.Handled = true;
                return;

            case VirtualKey.Left:
                vm.StepSeek(-5000);
                e.Handled = true;
                return;

            case VirtualKey.Right:
                vm.StepSeek(5000);
                e.Handled = true;
                return;

            case (VirtualKey)187:
            case (VirtualKey)221:
            case VirtualKey.Add:
                vm.StepSpeed(0.1f);
                e.Handled = true;
                return;

            case (VirtualKey)189:
            case (VirtualKey)219:
            case VirtualKey.Subtract:
                vm.StepSpeed(-0.1f);
                e.Handled = true;
                return;
        }

        ResetInactivityTimer();

        switch (e.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.K:
                vm.PlayPauseCommand.Execute(null);
                e.Handled = true;
                break;

            case VirtualKey.M:
                vm.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                break;

            case VirtualKey.F:
                vm.ToggleFullscreenCommand.Execute(null);
                e.Handled = true;
                break;

            case VirtualKey.H:
                if (!_isSecondaryWindow)
                {
                    vm.NavigateHomeCommand.Execute(null);
                }
                e.Handled = true;
                break;

            // Numeric Jump Shortcuts (0% through 90%)
            case VirtualKey.Number0:
            case VirtualKey.NumberPad0:
                vm.SeekToPercentage(0);
                e.Handled = true;
                break;

            case VirtualKey.Number1:
            case VirtualKey.NumberPad1:
                vm.SeekToPercentage(10);
                e.Handled = true;
                break;

            case VirtualKey.Number2:
            case VirtualKey.NumberPad2:
                vm.SeekToPercentage(20);
                e.Handled = true;
                break;

            case VirtualKey.Number3:
            case VirtualKey.NumberPad3:
                vm.SeekToPercentage(30);
                e.Handled = true;
                break;

            case VirtualKey.Number4:
            case VirtualKey.NumberPad4:
                vm.SeekToPercentage(40);
                e.Handled = true;
                break;

            case VirtualKey.Number5:
            case VirtualKey.NumberPad5:
                vm.SeekToPercentage(50);
                e.Handled = true;
                break;

            case VirtualKey.Number6:
            case VirtualKey.NumberPad6:
                vm.SeekToPercentage(60);
                e.Handled = true;
                break;

            case VirtualKey.Number7:
            case VirtualKey.NumberPad7:
                vm.SeekToPercentage(70);
                e.Handled = true;
                break;

            case VirtualKey.Number8:
            case VirtualKey.NumberPad8:
                vm.SeekToPercentage(80);
                e.Handled = true;
                break;

            case VirtualKey.Number9:
            case VirtualKey.NumberPad9:
                vm.SeekToPercentage(90);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
            case VirtualKey.Back:
                if (vm.IsFullscreen)
                {
                    vm.ToggleFullscreenCommand.Execute(null);
                }
                else
                {
                    vm.BackCommand.Execute(null);
                }
                e.Handled = true;
                break;
        }
    }

    private void SynchronizeMouseCursor()
    {
        bool shouldHideCursor = _isViewLoaded &&
                                _isPlaybackWindowActive &&
                                this.Visibility == Visibility.Visible &&
                                ViewModel is { IsControlsVisible: false } &&
                                IsPointerInsideClientArea();
        if (shouldHideCursor)
        {
            HideMouseCursor();
        }
        else
        {
            // A view only ever releases its own hide, so it can never reveal the cursor that another
            // playback window is keeping hidden for its own auto-hidden HUD.
            RestoreMouseCursor();
        }
    }

    private void HideMouseCursor()
    {
        CursorCoordinator.Hide(this);
    }

    private void RestoreMouseCursor()
    {
        CursorCoordinator.Restore(this);
    }

    /// <summary>
    /// Stores the top-level window handle used to decide whether the pointer is still inside this playback window.
    /// </summary>
    public void UseCursorWindow(IntPtr windowHandle)
    {
        _cursorWindowHandle = windowHandle;
    }

    internal void RestoreCursorFromNonClientPointer()
    {
        // The non-client pointer can be over any playback window, so reveal the shared cursor regardless of owner.
        CursorCoordinator.RestoreCurrent();
    }

    private bool IsPointerInsideClientArea()
    {
        return _cursorWindowHandle == IntPtr.Zero || IsCursorInsideClientArea();
    }

    private bool IsCursorInsideClientArea()
    {
        if (_cursorWindowHandle == IntPtr.Zero ||
            !GetCursorPos(out NativePoint point) ||
            !GetClientRect(_cursorWindowHandle, out NativeRect clientRect))
        {
            return false;
        }

        var origin = new NativePoint { X = 0, Y = 0 };
        if (!ClientToScreen(_cursorWindowHandle, ref origin))
        {
            return false;
        }

        return point.X >= origin.X && point.X < origin.X + clientRect.Right &&
               point.Y >= origin.Y && point.Y < origin.Y + clientRect.Bottom;
    }

    private static void SetNativeCursorVisible(bool visible)
    {
        ShowCursor(visible);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ShowCursor([MarshalAs(UnmanagedType.Bool)] bool show);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr windowHandle, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr windowHandle, ref NativePoint point);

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

    private void ResetInactivityTimer()
    {
        if (this.Visibility != Visibility.Visible)
        {
            return;
        }

        ViewModel?.TriggerInteraction();
        SynchronizeMouseCursor();
    }

    private void OnVolumeSliderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Both the Classic and Minimal volume sliders share this handler, so use the element
        // that raised the event rather than a specific slider instance.
        var sliderElement = sender as UIElement ?? VolumeSlider;
        var point = e.GetCurrentPoint(sliderElement);
        if (point.Properties.IsLeftButtonPressed ||
            e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _isUserDraggingVolumeSlider = true;
            ViewModel?.BeginControlInteraction();
        }
    }

    private void OnVolumeSliderPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingVolumeSlider)
        {
            ViewModel?.TriggerInteraction();
        }
    }

    private void OnVolumeSliderPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingVolumeSlider)
        {
            _isUserDraggingVolumeSlider = false;
            ViewModel?.EndControlInteraction();
        }
    }

    private void OnVolumeSliderPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingVolumeSlider)
        {
            _isUserDraggingVolumeSlider = false;
            ViewModel?.EndControlInteraction();
        }
    }

    private void OnTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(TimelineSlider);
        if (point.Properties.IsLeftButtonPressed && TimelineSlider.ActualWidth > 0)
        {
            _isUserDraggingSlider = true;
            TimelineSlider.CapturePointer(e.Pointer);

            double ratio = Math.Clamp(point.Position.X / TimelineSlider.ActualWidth, 0.0, 1.0);
            TimelineSlider.Value = ratio;

            ViewModel?.BeginSeek();
            ViewModel?.SeekPreview(ratio);
            ResetInactivityTimer();
            e.Handled = true;
        }
    }

    private void OnTimelinePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingSlider && TimelineSlider.ActualWidth > 0)
        {
            var point = e.GetCurrentPoint(TimelineSlider);
            double ratio = Math.Clamp(point.Position.X / TimelineSlider.ActualWidth, 0.0, 1.0);
            TimelineSlider.Value = ratio;

            ViewModel?.SeekPreview(ratio);
            ResetInactivityTimer();
            e.Handled = true;
        }
    }

    private void OnTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingSlider)
        {
            _isUserDraggingSlider = false;
            try
            {
                TimelineSlider.ReleasePointerCapture(e.Pointer);
            }
            catch
            {
                // Best effort release
            }

            if (TimelineSlider.ActualWidth > 0)
            {
                var point = e.GetCurrentPoint(TimelineSlider);
                double ratio = Math.Clamp(point.Position.X / TimelineSlider.ActualWidth, 0.0, 1.0);
                TimelineSlider.Value = ratio;
                ViewModel?.EndSeek(ratio);
            }
            else
            {
                ViewModel?.EndSeek(TimelineSlider.Value);
            }

            ResetInactivityTimer();
            e.Handled = true;
        }
    }

    private void OnTimelinePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingSlider)
        {
            _isUserDraggingSlider = false;
            ViewModel?.EndSeek(TimelineSlider.Value);
            ResetInactivityTimer();
        }
    }

    private void OnMinimalTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(MinimalTimelineSlider);
        if (point.Properties.IsLeftButtonPressed && MinimalTimelineSlider.ActualWidth > 0)
        {
            _isUserDraggingMinimalSlider = true;
            MinimalTimelineSlider.CapturePointer(e.Pointer);

            double ratio = Math.Clamp(point.Position.X / MinimalTimelineSlider.ActualWidth, 0.0, 1.0);
            MinimalTimelineSlider.Value = ratio;

            ViewModel?.BeginSeek();
            ViewModel?.SeekPreview(ratio);
            ResetInactivityTimer();
            e.Handled = true;
        }
    }

    private void OnMinimalTimelinePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingMinimalSlider && MinimalTimelineSlider.ActualWidth > 0)
        {
            var point = e.GetCurrentPoint(MinimalTimelineSlider);
            double ratio = Math.Clamp(point.Position.X / MinimalTimelineSlider.ActualWidth, 0.0, 1.0);
            MinimalTimelineSlider.Value = ratio;

            ViewModel?.SeekPreview(ratio);
            ResetInactivityTimer();
            e.Handled = true;
        }
    }

    private void OnMinimalTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isUserDraggingMinimalSlider)
        {
            return;
        }

        _isUserDraggingMinimalSlider = false;
        try
        {
            MinimalTimelineSlider.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Best effort release
        }

        if (MinimalTimelineSlider.ActualWidth > 0)
        {
            var point = e.GetCurrentPoint(MinimalTimelineSlider);
            double ratio = Math.Clamp(point.Position.X / MinimalTimelineSlider.ActualWidth, 0.0, 1.0);
            MinimalTimelineSlider.Value = ratio;
            ViewModel?.EndSeek(ratio);
        }
        else
        {
            ViewModel?.EndSeek(MinimalTimelineSlider.Value);
        }

        ResetInactivityTimer();
        e.Handled = true;
    }

    private void OnMinimalTimelinePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isUserDraggingMinimalSlider)
        {
            _isUserDraggingMinimalSlider = false;
            ViewModel?.EndSeek(MinimalTimelineSlider.Value);
            ResetInactivityTimer();
        }
    }

    private void MinimalTimelineSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        // Mirrors the Classic timeline: only user-driven changes seek, so background
        // position updates from the player never feed back into the engine.
        if (!_isUserDraggingMinimalSlider && ViewModel != null && !ViewModel.IsUpdatingFromPlayer)
        {
            if (Math.Abs(e.NewValue - ViewModel.ProgressRatio) > 0.001)
            {
                ViewModel.SeekToRatio(e.NewValue);
                ResetInactivityTimer();
            }
        }
    }

    private void TimelineSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        // Only trigger seek from ValueChanged if NOT actively handled by pointer drag/click
        // and NOT caused by background playback position updates from LibVLC
        if (!_isUserDraggingSlider && ViewModel != null && !ViewModel.IsUpdatingFromPlayer)
        {
            if (Math.Abs(e.NewValue - ViewModel.ProgressRatio) > 0.001)
            {
                ViewModel.SeekToRatio(e.NewValue);
                ResetInactivityTimer();
            }
        }
    }
}
