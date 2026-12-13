using System.Threading.Tasks;

namespace MovieTime.App.ViewModels;

public interface IOnlineStreamingDialogService
{
    Task<string?> PickDownloadDestinationAsync(string suggestedFileName, string extension);
    Task<bool> ConfirmReplaceAsync(string destinationPath);
    Task<bool> OpenWebsiteAsync(System.Uri uri) => Task.FromResult(false);
}
