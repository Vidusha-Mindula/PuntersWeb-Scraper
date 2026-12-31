using System.Text;
using PuntersScraper.App.ViewModels;

namespace PuntersScraper.App.Services;

/// <summary>Builds the text report downloaded from the Errors tab.</summary>
public static class ErrorReport
{
    public static string Build(IReadOnlyCollection<ErrorLogEntry> errors, string appVersion, string machineName, DateTime generatedAt)
    {
        var text = new StringBuilder();
        text.AppendLine("Punters Meetings Scraper - error report");
        text.AppendLine($"Generated: {generatedAt:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"Version:   {appVersion}");
        text.AppendLine($"Computer:  {machineName}");
        text.AppendLine($"Errors:    {errors.Count}");
        foreach (var area in errors.GroupBy(e => e.Area).OrderByDescending(g => g.Count()))
            text.AppendLine($"  {area.Key}: {area.Count()}");

        var number = 0;
        foreach (var error in errors.OrderBy(e => e.Time))
        {
            text.AppendLine();
            text.AppendLine(new string('-', 70));
            text.AppendLine($"#{++number}  {error.Time:yyyy-MM-dd HH:mm:ss}  {error.Area}");
            if (error.Subject.Length > 0) text.AppendLine($"For:     {error.Subject}");
            if (error.Race.Length > 0) text.AppendLine($"Race:    {error.Race}");
            text.AppendLine($"Message: {error.Message}");
            if (!string.IsNullOrWhiteSpace(error.Details))
            {
                text.AppendLine("Details:");
                text.AppendLine(error.Details);
            }
        }

        return text.ToString();
    }
}
