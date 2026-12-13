using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MovieTime.App.ViewModels;
using Windows.Storage.Pickers;

namespace MovieTime.App.Services;

public sealed class WinUiOnlineStreamingDialogService : IOnlineStreamingDialogService
{
    public async Task<string?> PickDownloadDestinationAsync(string suggestedFileName, string extension)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = suggestedFileName
        };
        var safeExtension = extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
        var videoExtensions = new[]
        {
            safeExtension, ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v", ".mpg", ".mpeg",
            ".wmv", ".ogv", ".flv", ".3gp", ".ts", ".m2ts", ".asf"
        }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        picker.FileTypeChoices.Add("Video", videoExtensions);

        var window = App.Current.MainWindow;
        if (window == null)
        {
            return null;
        }

        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public async Task<bool> OpenWebsiteAsync(Uri uri)
    {
        if (uri.Scheme != "https" || !MovieTime.Core.Streaming.OnlineAddressPolicy.IsWebAddress(uri)) return false;
        return await Windows.System.Launcher.LaunchUriAsync(uri);
    }

    public async Task<bool> ConfirmReplaceAsync(string destinationPath)
    {
        if (App.Current.MainWindow?.Content is not FrameworkElement root)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = "Replace existing file?",
            Content = $"A file already exists at:\n{destinationPath}\n\nReplace it only after the new download completes?",
            PrimaryButtonText = "Replace",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root.XamlRoot
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
