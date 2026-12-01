using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MovieTime.App.ViewModels;

namespace MovieTime.App.Controls;

/// <summary>
/// Liquid Glass in-app update notification banner hosted cleanly outside media playback.
/// </summary>
public sealed partial class UpdateNotificationBanner : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(UpdateNotificationViewModel),
            typeof(UpdateNotificationBanner),
            new PropertyMetadata(null));

    public UpdateNotificationViewModel? ViewModel
    {
        get => (UpdateNotificationViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public UpdateNotificationBanner()
    {
        this.InitializeComponent();
    }
}
