using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using PuntersScraper.App.Services;

namespace PuntersScraper.App.ViewModels;

/// <summary>
/// The Errors tab: every error since the app was opened (or the list was last cleared), across
/// scrapes, since the status line only ever holds the latest message. An error stays listed even
/// if a retry succeeds later.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Newest first.</summary>
    public ObservableCollection<ErrorLogEntry> Errors { get; } = new();

    public string ErrorsTabHeader => Errors.Count > 0 ? $"Errors ({Errors.Count})" : "Errors";

    private void LogError(string area, string subject, Exception ex, string race = "") =>
        LogError(area, subject, ex.Message, race, ex.ToString());

    /// <summary>Safe to call from any thread.</summary>
    private void LogError(string area, string subject, string message, string race = "", string? details = null)
    {
        var entry = new ErrorLogEntry { Area = area, Subject = subject, Race = race, Message = message, Details = details };

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(() => AddError(entry));
        else
            AddError(entry);
    }

    private void AddError(ErrorLogEntry entry)
    {
        Errors.Insert(0, entry);
        RefreshErrorState();
    }

    private void RefreshErrorState()
    {
        OnPropertyChanged(nameof(ErrorsTabHeader));
        DownloadErrorReportCommand.NotifyCanExecuteChanged();
        ClearErrorsCommand.NotifyCanExecuteChanged();
    }

    private bool HasErrors() => Errors.Count > 0;

    [RelayCommand(CanExecute = nameof(HasErrors))]
    private void DownloadErrorReport()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save error report",
            Filter = "Text file (*.txt)|*.txt",
            DefaultExt = ".txt",
            FileName = $"PuntersScraper-errors-{DateTime.Now:yyyy-MM-dd-HHmmss}.txt",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            File.WriteAllText(dialog.FileName,
                ErrorReport.Build(Errors, AppVersion, Environment.MachineName, DateTime.Now));
            StatusText = $"Error report saved to {dialog.FileName}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify("Couldn't save the error report", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasErrors))]
    private void ClearErrors()
    {
        Errors.Clear();
        RefreshErrorState();
    }

    /// <summary>Passes progress on while remembering the last message, for calls that report why
    /// they failed only through progress.</summary>
    private sealed class LastMessageProgress(IProgress<string> inner) : IProgress<string>
    {
        public string? Last { get; private set; }

        public void Report(string value)
        {
            Last = value;
            inner.Report(value);
        }
    }
}
