using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PuntersScraper.Core.Scraping;

namespace PuntersScraper.App.ViewModels;

/// <summary>The Browser tab's "Clear browser data" button.</summary>
public sealed partial class MainViewModel
{
    [ObservableProperty]
    private string browserDataStatus = "";

    private bool CanClearBrowserData() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanClearBrowserData))]
    private async Task ClearBrowserDataAsync()
    {
        BrowserDataStatus = "Clearing...";
        try
        {
            var result = await Task.Run(() => ScraperBrowserData.Clear(ScraperBrowserData.DefaultRoot));
            BrowserDataStatus =
                $"Cleared {result.BytesFreed / 1024d / 1024d:0.0} MB" +
                (result.ClearanceRemoved ? " and the saved Cloudflare pass." : ". There was no saved Cloudflare pass.") +
                (result.LeftBehind > 0 ? $" {result.LeftBehind} folder(s) skipped because they are in use or locked." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BrowserDataStatus = $"Couldn't clear everything: {ex.Message}";
            LogError("Browser data", "", ex);
        }
    }
}
