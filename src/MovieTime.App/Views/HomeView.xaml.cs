using System;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using MovieTime.App.ViewModels;
using Windows.System;

namespace MovieTime.App.Views;

public sealed partial class HomeView : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(HomeViewModel),
            typeof(HomeView),
            new PropertyMetadata(null, OnViewModelChanged));

    private Storyboard? _chevronStoryboard;

    public HomeViewModel? ViewModel
    {
        get => (HomeViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public HomeView()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
        this.KeyDown += OnKeyDown;
        this.PreviewKeyDown += OnHomePreviewKeyDown;
        this.SizeChanged += OnHomeSizeChanged;
    }

    private static async void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view)
        {
            if (e.OldValue is HomeViewModel oldVm)
            {
                oldVm.PropertyChanged -= view.OnViewModelPropertyChanged;
            }

            if (e.NewValue is HomeViewModel vm)
            {
                vm.PropertyChanged += view.OnViewModelPropertyChanged;
                view.AnimateMenuChevron(vm.IsNavigationMenuOpen);
                await vm.InitializeAsync();
            }
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        FloatingNavMenu?.UpdateAvailableHeight(this.ActualHeight);

        if (ViewModel != null)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            AnimateMenuChevron(ViewModel.IsNavigationMenuOpen);
            await ViewModel.InitializeAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnHomeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FloatingNavMenu?.UpdateAvailableHeight(e.NewSize.Height);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        if (e.PropertyName == nameof(HomeViewModel.IsNavigationMenuOpen))
        {
            bool isOpen = ViewModel.IsNavigationMenuOpen;
            AnimateMenuChevron(isOpen);

            if (isOpen)
            {
                FloatingNavMenu?.UpdateAvailableHeight(this.ActualHeight);
            }
            else if (FloatingNavMenu != null && FloatingNavMenu.ContainsKeyboardFocus())
            {
                HomeMenuTriggerButton?.Focus(FocusState.Programmatic);
            }
        }
    }

    private void AnimateMenuChevron(bool isOpen)
    {
        if (HomeChevronRotate == null)
        {
            return;
        }

        try
        {
            _chevronStoryboard?.Stop();
        }
        catch
        {
            // Ignore animation stop failures during teardown
        }

        var animation = new DoubleAnimation
        {
            To = isOpen ? 180.0 : 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, HomeChevronRotate);
        Storyboard.SetTargetProperty(animation, "Angle");

        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        _chevronStoryboard = storyboard;
        storyboard.Begin();
    }

    private void OnHomeMenuTriggerClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        FloatingNavMenu?.UpdateAvailableHeight(this.ActualHeight);
        ViewModel.ToggleNavigationMenuCommand.Execute(null);
    }

    private void OnNavigationMenuDestinationSelected(string destination)
    {
        ViewModel?.NavigateMenuDestinationCommand.Execute(destination);
    }

    private void OnNavigationMenuCloseRequested()
    {
        if (ViewModel != null)
        {
            ViewModel.IsNavigationMenuOpen = false;
        }

        HomeMenuTriggerButton?.Focus(FocusState.Keyboard);
    }

    private void OnBackdropPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.IsNavigationMenuOpen = false;
            ViewModel.IsSidebarOpen = false;
        }

        e.Handled = true;
    }

    private void OnHomePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && ViewModel != null && (ViewModel.IsNavigationMenuOpen || ViewModel.IsSidebarOpen))
        {
            ViewModel.IsNavigationMenuOpen = false;
            ViewModel.IsSidebarOpen = false;
            e.Handled = true;
            HomeMenuTriggerButton?.Focus(FocusState.Keyboard);
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && ViewModel != null && (ViewModel.IsNavigationMenuOpen || ViewModel.IsSidebarOpen))
        {
            ViewModel.IsNavigationMenuOpen = false;
            ViewModel.IsSidebarOpen = false;
            e.Handled = true;
        }
    }

    /// <summary>
    /// Smoothly resets scroll offset to the top of the Home experience.
    /// </summary>
    public void ScrollToTop()
    {
        HomeScrollViewer?.ChangeView(0, 0, null, disableAnimation: false);
    }
}
