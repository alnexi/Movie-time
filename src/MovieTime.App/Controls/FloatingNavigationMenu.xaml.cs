using System;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace MovieTime.App.Controls;

/// <summary>
/// Floating Liquid Glass dropdown navigation menu anchored beneath the top-left Home navigation pill.
/// </summary>
public sealed partial class FloatingNavigationMenu : UserControl
{
    private static readonly Color ActiveForegroundColor = Colors.White;
    private static readonly Color InactiveForegroundColor = Color.FromArgb(255, 214, 214, 223);

    private int _animationGeneration;
    private Storyboard? _activeStoryboard;
    private Button[] _orderedMenuButtons = Array.Empty<Button>();

    public static readonly DependencyProperty IsOpenProperty =
        DependencyProperty.Register(
            nameof(IsOpen),
            typeof(bool),
            typeof(FloatingNavigationMenu),
            new PropertyMetadata(false, OnIsOpenChanged));

    public static readonly DependencyProperty ActiveDestinationProperty =
        DependencyProperty.Register(
            nameof(ActiveDestination),
            typeof(string),
            typeof(FloatingNavigationMenu),
            new PropertyMetadata("Home", OnActiveDestinationChanged));

    public event Action<string>? DestinationSelected;
    public event Action? CloseRequested;

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public string ActiveDestination
    {
        get => (string)GetValue(ActiveDestinationProperty);
        set => SetValue(ActiveDestinationProperty, value);
    }

    public FloatingNavigationMenu()
    {
        this.InitializeComponent();
        _orderedMenuButtons = new[]
        {
            HomeMenuButton,
            MoviesMenuButton,
            TvShowsMenuButton,
            MLibraryMenuButton,
            OnlineStreamingMenuButton,
            PlaylistsMenuButton,
            SettingsMenuButton
        };

        UpdateActiveDestinationVisuals(ActiveDestination);
    }

    /// <summary>
    /// Constrains the panel height so the menu remains cleanly bounded when the window shrinks.
    /// </summary>
    public void UpdateAvailableHeight(double containerHeight)
    {
        if (double.IsNaN(containerHeight) || containerHeight <= 0)
        {
            return;
        }

        // Menu is anchored around Y=70px; reserve 16px bottom margin so items stay reachable.
        GlassPanelBorder.MaxHeight = Math.Max(140.0, containerHeight - 86.0);
    }

    /// <summary>
    /// Returns true if keyboard focus currently resides inside one of the menu controls.
    /// </summary>
    public bool ContainsKeyboardFocus()
    {
        if (XamlRoot == null)
        {
            return false;
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused != null)
        {
            if (ReferenceEquals(focused, this))
            {
                return true;
            }

            focused = VisualTreeHelper.GetParent(focused);
        }

        return false;
    }

    /// <summary>
    /// Moves focus to the currently active menu item for keyboard accessibility.
    /// </summary>
    public void FocusActiveItem()
    {
        var active = ActiveDestination ?? "Home";
        foreach (var button in _orderedMenuButtons)
        {
            if (string.Equals(button.Tag as string, active, StringComparison.OrdinalIgnoreCase))
            {
                button.Focus(FocusState.Keyboard);
                return;
            }
        }

        HomeMenuButton.Focus(FocusState.Keyboard);
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FloatingNavigationMenu menu && e.NewValue is bool isOpen)
        {
            menu.UpdateMenuVisual(isOpen);
        }
    }

    private static void OnActiveDestinationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FloatingNavigationMenu menu)
        {
            menu.UpdateActiveDestinationVisuals(e.NewValue as string);
        }
    }

    private void UpdateActiveDestinationVisuals(string? activeDestination)
    {
        var active = string.IsNullOrWhiteSpace(activeDestination) ? "Home" : activeDestination.Trim();

        ApplyItemVisualState("Home", active, HomeActiveSurface, HomeIconPath, HomeLabel);
        ApplyItemVisualState("Movies", active, MoviesActiveSurface, MoviesIconPath, MoviesLabel);
        ApplyItemVisualState("TV Shows", active, TvShowsActiveSurface, TvShowsIconPath, TvShowsLabel);
        ApplyItemVisualState("MLibrary", active, MLibraryActiveSurface, MLibraryIconPath, MLibraryLabel);
        ApplyItemVisualState("Online Streaming", active, OnlineStreamingActiveSurface, OnlineStreamingIconPath, OnlineStreamingLabel);
        ApplyItemVisualState("Playlists", active, PlaylistsActiveSurface, PlaylistsIconPath, PlaylistsLabel);
        ApplyItemVisualState("Settings", active, SettingsActiveSurface, SettingsIconPath, SettingsLabel);
    }

    private static void ApplyItemVisualState(string itemKey, string activeKey, Border activeSurface, Microsoft.UI.Xaml.Shapes.Path iconPath, TextBlock label)
    {
        bool isActive = string.Equals(itemKey, activeKey, StringComparison.OrdinalIgnoreCase);
        var foregroundBrush = new SolidColorBrush(isActive ? ActiveForegroundColor : InactiveForegroundColor);
        activeSurface.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        iconPath.Stroke = foregroundBrush;
        label.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium;
        label.Foreground = foregroundBrush;
    }

    private void UpdateMenuVisual(bool isOpen)
    {
        int generation = ++_animationGeneration;
        StopActiveAnimation();

        if (isOpen)
        {
            bool wasCollapsed = this.Visibility != Visibility.Visible;
            if (wasCollapsed)
            {
                MenuRoot.Opacity = 0;
                MenuTranslate.Y = -6;
                this.Visibility = Visibility.Visible;
            }

            MenuRoot.IsHitTestVisible = true;

            var storyboard = new Storyboard();

            var fadeIn = new DoubleAnimation
            {
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(155)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fadeIn, MenuRoot);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");

            var slideDown = new DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(155)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slideDown, MenuTranslate);
            Storyboard.SetTargetProperty(slideDown, "Y");

            storyboard.Children.Add(fadeIn);
            storyboard.Children.Add(slideDown);
            _activeStoryboard = storyboard;
            storyboard.Begin();
        }
        else
        {
            MenuRoot.IsHitTestVisible = false;

            if (this.Visibility != Visibility.Visible)
            {
                MenuRoot.Opacity = 0;
                MenuTranslate.Y = -6;
                return;
            }

            var storyboard = new Storyboard();

            var fadeOut = new DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(130)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(fadeOut, MenuRoot);
            Storyboard.SetTargetProperty(fadeOut, "Opacity");

            var slideUp = new DoubleAnimation
            {
                To = -4.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(130)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(slideUp, MenuTranslate);
            Storyboard.SetTargetProperty(slideUp, "Y");

            storyboard.Children.Add(fadeOut);
            storyboard.Children.Add(slideUp);
            storyboard.Completed += (_, _) =>
            {
                if (generation != _animationGeneration || IsOpen)
                {
                    return;
                }

                this.Visibility = Visibility.Collapsed;
                MenuRoot.Opacity = 0;
                MenuTranslate.Y = -6;
            };

            _activeStoryboard = storyboard;
            storyboard.Begin();
        }
    }

    private void StopActiveAnimation()
    {
        if (_activeStoryboard == null)
        {
            return;
        }

        try
        {
            _activeStoryboard.Stop();
        }
        catch
        {
            // Ignore animation state exceptions when visual tree is detaching
        }
        finally
        {
            _activeStoryboard = null;
        }
    }

    private void OnMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string destination } && !string.IsNullOrWhiteSpace(destination))
        {
            DestinationSelected?.Invoke(destination);
        }
    }

    private void OnMenuRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Prevent clicks inside menu padding, dividers, or headers from reaching outside-dismiss backdrop or HeroBanner
        e.Handled = true;
    }

    private void OnMenuPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseRequested?.Invoke();
            return;
        }

        if (e.Key != VirtualKey.Down && e.Key != VirtualKey.Up && e.Key != VirtualKey.Home && e.Key != VirtualKey.End)
        {
            return;
        }

        if (_orderedMenuButtons.Length == 0 || XamlRoot == null)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot) as Button;
        int currentIndex = focused != null ? Array.IndexOf(_orderedMenuButtons, focused) : -1;

        int nextIndex = e.Key switch
        {
            VirtualKey.Home => 0,
            VirtualKey.End => _orderedMenuButtons.Length - 1,
            VirtualKey.Down => currentIndex < 0 ? 0 : (currentIndex + 1) % _orderedMenuButtons.Length,
            VirtualKey.Up => currentIndex < 0 ? _orderedMenuButtons.Length - 1 : (currentIndex - 1 + _orderedMenuButtons.Length) % _orderedMenuButtons.Length,
            _ => -1
        };

        if (nextIndex >= 0 && nextIndex < _orderedMenuButtons.Length)
        {
            _orderedMenuButtons[nextIndex].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }
}
