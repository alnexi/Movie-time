using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MovieTime.App.ViewModels;

namespace MovieTime.App.Views;

public sealed partial class OnlineStreamingView : UserControl
{
    public OnlineStreamingViewModel? ViewModel
    {
        get => (OnlineStreamingViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(OnlineStreamingViewModel),
        typeof(OnlineStreamingView),
        new PropertyMetadata(null));

    public OnlineStreamingView()
    {
        InitializeComponent();
    }
}
