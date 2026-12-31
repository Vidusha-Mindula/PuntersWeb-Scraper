namespace PuntersScraper.App.ViewModels;

/// <summary>One error shown in the Errors tab and written to the downloadable report.</summary>
public sealed class ErrorLogEntry
{
    public DateTime Time { get; init; } = DateTime.Now;

    /// <summary>What the app was doing, e.g. "Race detail" or "S3 upload".</summary>
    public string Area { get; init; } = "";

    /// <summary>The meeting, date or file it was about. Empty when it concerns the whole run.</summary>
    public string Subject { get; init; } = "";

    /// <summary>E.g. "R4". Empty when it isn't about one race.</summary>
    public string Race { get; init; } = "";

    public string Message { get; init; } = "";

    /// <summary>The full exception text, for the report only.</summary>
    public string? Details { get; init; }
}
