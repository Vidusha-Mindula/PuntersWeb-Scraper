using PuntersScraper.App.Services;
using PuntersScraper.App.ViewModels;

namespace PuntersScraper.Tests;

public class ErrorReportTests
{
    [Fact]
    public void ListsEveryErrorOldestFirst_WithDetails()
    {
        var start = new DateTime(2026, 12, 31, 10, 0, 0);
        var errors = new[]
        {
            new ErrorLogEntry { Time = start.AddMinutes(5), Area = "S3 upload", Subject = "a.json", Message = "second" },
            new ErrorLogEntry { Time = start, Area = "Race detail", Subject = "Swan Hill", Race = "R4", Message = "first", Details = "stack trace" },
        };

        var report = ErrorReport.Build(errors, "4.2.0", "PC-1", start.AddHours(1));

        Assert.Contains("Errors:    2", report);
        Assert.Contains("Version:   4.2.0", report);
        Assert.Contains("Swan Hill", report);
        Assert.Contains("R4", report);
        Assert.Contains("stack trace", report);
        Assert.True(report.IndexOf("Message: first") < report.IndexOf("Message: second"));
    }
}
