namespace PuntersScraper.Core.Scraping;

/// <summary>
/// The browser data this scraper keeps on disk: throwaway per-session profiles (cache, cookies)
/// and the saved Cloudflare clearance. Entirely separate from the user's own Chrome/Edge profile.
/// </summary>
public static class ScraperBrowserData
{
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PuntersWebScraper", "browser-profile");

    internal const string ClearanceFileName = "cf-clearance.json";

    public readonly record struct ClearResult(long BytesFreed, bool ClearanceRemoved, int LeftBehind);

    /// <summary>
    /// Deletes the leftover session profiles, the old single-profile folders and the saved
    /// clearance. Anything else under <paramref name="root"/> is left alone, and so is a profile
    /// a running browser is using (another copy of the app may be mid-scrape).
    /// </summary>
    public static ClearResult Clear(string root)
    {
        var sessions = Path.Combine(root, "sessions");
        var folders = new List<string> { Path.Combine(root, "edge"), Path.Combine(root, "chrome") };
        if (Directory.Exists(sessions)) folders.AddRange(Directory.GetDirectories(sessions));

        long freed = 0;
        var leftBehind = 0;
        foreach (var folder in folders.Where(Directory.Exists))
        {
            if (IsInUse(folder))
            {
                leftBehind++;
                continue;
            }

            try
            {
                var size = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                Directory.Delete(folder, recursive: true);
                freed += size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftBehind++;
            }
        }

        var clearance = Path.Combine(root, ClearanceFileName);
        var hadClearance = File.Exists(clearance);
        if (hadClearance) File.Delete(clearance);

        return new ClearResult(freed, hadClearance, leftBehind);
    }

    /// <summary>Chromium holds a "lockfile" open in its profile for as long as it's running.</summary>
    private static bool IsInUse(string profile)
    {
        var lockFile = Path.Combine(profile, "lockfile");
        if (!File.Exists(lockFile)) return false;
        try
        {
            using var stream = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
