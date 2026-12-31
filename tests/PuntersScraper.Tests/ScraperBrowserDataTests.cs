using System.IO;
using PuntersScraper.Core.Scraping;

namespace PuntersScraper.Tests;

public sealed class ScraperBrowserDataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("punters-browser-data").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string AddFile(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "12345");
        return path;
    }

    [Fact]
    public void Clear_RemovesSessionsAndClearance_ButNothingElse()
    {
        AddFile("sessions", "a", "Cache", "data");
        var clearance = AddFile("cf-clearance.json");
        var other = AddFile("edge-backup-1", "data");

        var result = ScraperBrowserData.Clear(_root);

        Assert.Equal(new ScraperBrowserData.ClearResult(5, true, 0), result);
        Assert.False(Directory.Exists(Path.Combine(_root, "sessions", "a")));
        Assert.False(File.Exists(clearance));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Clear_LeavesAProfileInUseUntouched()
    {
        var data = AddFile("sessions", "running", "Cache", "data");
        using var held = File.Open(AddFile("sessions", "running", "lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = ScraperBrowserData.Clear(_root);

        Assert.Equal(1, result.LeftBehind);
        Assert.True(File.Exists(data));
    }

    [Fact]
    public void Clear_NothingStored_DoesNothing() =>
        Assert.Equal(default, ScraperBrowserData.Clear(Path.Combine(_root, "missing")));
}
