using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PuntersScraper.Shared.Json;
using PuntersScraper.Shared.Models;
using PuntersScraper.Shared.Scraping;

namespace PuntersScraper.Core.Scraping;

/// <summary>
/// Scrapes Punters.com.au's meeting/race listings for a given discipline and date, and emits
/// the shared <see cref="Meeting"/>/<see cref="RaceDetail"/> DTOs (from
/// PuntersScraper.Shared) that TroyenRaceIngestor expects.
///
/// Punters.com.au is a Nuxt 3 app with an "_apollo:default" cache, reachable via
/// document.getElementById('__nuxt').__vue_app__.config.globalProperties.$nuxt.payload.data.
/// We drive the site's own UI and read whatever it already resolved rather than firing our own
/// request (api.punters.com.au sits behind bot-detection/CORS restrictions that reject an
/// independently injected request).
///
/// A few things worth noting for anyone maintaining this:
///   - Punters' meeting-list query returns per-event racePrizeMoneyValue/racePrizeMoneyUnit —
///     the race's prize money in its OWN native currency (e.g. GBP for a UK meeting), not AUD.
///     There is no separate always-AUD field at this level (confirmed by inspecting the raw
///     cache entry directly). The race's own page (event(...) query, read in
///     <see cref="ExtractRaceDetailAsync"/>) exposes the AUD figure Punters itself computes —
///     event.racePrizeMoney (total) and event.prizeMoney[].value (per-place breakdown), the same
///     numbers shown in that race's own "Prize Money" popover — so <see cref="ScrapeRaceAsync"/>
///     overwrites the passed-in RaceEvent's prize money with those once available, no external
///     FX lookup needed.
///   - Punters' meeting-list query also returns a per-meeting weather object (but no per-event
///     weather), so that single value is copied onto every event when building the meeting
///     export.
///   - Punters exposes a real free-text silk description (selection/competitor.racingColours)
///     for almost every runner, so the SilkSvgDescriber image-based fallback (used defensively
///     here too) should rarely actually trigger.
///   - For meetings/races that haven't finished processing yet, prize money breakdown and
///     historical form/stats for a given runner are simply absent from the API.
/// </summary>
public sealed class PuntersScraperService : IPuntersScraperService
{
    private const string BaseUrl = "https://www.punters.com.au";

    private const int MaxTabDaysAhead = 4;
    private const int MaxTabDaysBack = 1;

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowser? _cdpBrowser;
    private IBrowserContext? _context;
    private Process? _browserProcess;
    private string? _profileDir;
    private bool _headless;
    private bool _hideWindow;
    private string _browserName = "";
    private DateTime _launchedAtUtc;
    private DateTime? _firefoxLaunchedAt;
    private Action? _onManualVerificationNeeded;

    // Several race tabs can be challenged at once, but a person can only deal with one, and
    // solving one normally clears the rest (they share the clearance cookie).
    private readonly SemaphoreSlim _manualVerificationLock = new(1, 1);
    private DateTime _lastManualVerificationUtc = DateTime.MinValue;
    private int _navigationTimeoutMs = 45_000;
    private int _settleDelayMs = 1500;

    public async Task InitializeAsync(ScraperOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ScraperOptions();
        _headless = options.Headless;
        _hideWindow = !options.Headless && options.HideWindow;
        _onManualVerificationNeeded = options.OnManualVerificationNeeded;

        _playwright = await Playwright.CreateAsync();
        _launchedAtUtc = DateTime.UtcNow;

        // Firefox is a different engine entirely: none of Chromium's automation-fingerprint or
        // bot-detection workarounds apply to it, so it launches plain (see ScraperBrowserChoice's
        // doc comment for why that also means it's less proven against Punters' bot-detection).
        if (options.Browser == ScraperBrowserChoice.Firefox)
        {
            // Firefox has no equivalent of Chromium's "--window-position" launch argument, so
            // "hidden but not headless" (see HideWindow's doc comment on ScraperOptions) has to
            // happen after the fact instead of via a launch flag — see OffScreenWindowMover.
            var launchedAt = DateTime.UtcNow;
            _firefoxLaunchedAt = launchedAt;
            _browser = await _playwright.Firefox.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = options.Headless
            });

            if (!options.Headless && options.HideWindow)
            {
                // 20s upper bound to allow for first-run Firefox profile creation, which is much
                // slower than a normal launch — TryMoveOffScreenAsync returns well before that in
                // the common case, shortly after it confirms a window was actually moved.
                await OffScreenWindowMover.TryMoveOffScreenAsync(
                    "firefox", launchedAt, TimeSpan.FromSeconds(20), cancellationToken);
            }

            _browserName = $"Firefox {_browser.Version}";
            _context = await _browser.NewContextAsync(new BrowserNewContextOptions
            {
                ViewportSize = new ViewportSize { Width = 1400, Height = 900 },
                Locale = "en-AU",
                TimezoneId = "Australia/Sydney"
            });
            await _context.AddInitScriptAsync(
                "Object.defineProperty(navigator, 'webdriver', { get: () => undefined });");
        }
        else
        {
            // A Playwright-LAUNCHED Chromium/Edge — even with AutomationControlled disabled —
            // still carries other automation fingerprints (--enable-automation, injected CDP init
            // scripts) that Cloudflare's Turnstile challenge on Punters detects and refuses to
            // validate (its own error 600010), even when the checkbox is genuinely clicked. This
            // was confirmed by a sibling scraper against this exact site: the fix isn't a smarter
            // click, it's not looking automated in the first place. So when the real system
            // browser is actually installed, this starts it as an ordinary OS process (nothing
            // Playwright-specific about the launch) and attaches to it over CDP instead — see
            // InitViaCdpAsync. Only when that executable can't be found does this fall back to the
            // previous Playwright-launched approach, which remains just as exposed to the same
            // detection as before.
            var executablePath = options.Browser == ScraperBrowserChoice.Edge
                ? FindEdgeExecutablePath()
                : FindChromeExecutablePath();

            if (executablePath is not null)
            {
                await InitViaCdpAsync(executablePath, options, cancellationToken);
                _browserName = $"installed {options.Browser} {_cdpBrowser!.Version}";
            }
            else
            {
                var args = new List<string> { "--disable-blink-features=AutomationControlled" };
                if (!options.Headless && options.HideWindow)
                {
                    args.Add("--window-position=-32000,-32000");

                    // Chromium treats a window positioned off-screen as occluded/not-visible and applies
                    // the same throttling it uses for background tabs (reduced timers, skipped
                    // rendering) - confirmed by testing: the full-form scroll-triggered lazy load
                    // (ScrapeFullFormsAsync's getFullFormsBySelectionIds request) never fired at all with
                    // the window off-screen, but worked immediately in a normal visible window. These
                    // flags disable that throttling specifically for occluded/backgrounded windows/timers
                    // without changing anything JS-visible on the page, so they shouldn't affect
                    // bot-detection.
                    args.Add("--disable-backgrounding-occluded-windows");
                    args.Add("--disable-renderer-backgrounding");
                    args.Add("--disable-background-timer-throttling");
                }

                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = options.Headless,
                    Args = args,
                    Channel = options.Browser == ScraperBrowserChoice.Edge ? "msedge" : null
                });

                // No UserAgent override here (deliberately): a hardcoded string goes stale the
                // moment the bundled Chromium build moves on, and Playwright's UserAgent option
                // only rewrites the User-Agent header/navigator.userAgent — it does NOT touch the
                // Sec-CH-UA Client Hints headers, which keep reporting the browser's real version
                // regardless. Confirmed by testing: with a stale "Chrome/124" override in place,
                // the browser was still sending `sec-ch-ua: "Chromium";v="149"` (its real, much
                // newer bundled version) on every request — a UA/Client-Hints mismatch that's a
                // well-known, highly reliable bot signal.
                _browserName = $"built-in Chromium {_browser.Version}, because {options.Browser} was not found on this PC";
                _context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    ViewportSize = new ViewportSize { Width = 1400, Height = 900 },
                    Locale = "en-AU",
                    TimezoneId = "Australia/Sydney"
                });
                await _context.AddInitScriptAsync(
                    "Object.defineProperty(navigator, 'webdriver', { get: () => undefined });");
            }
        }

        _navigationTimeoutMs = options.NavigationTimeoutMs;
        _settleDelayMs = options.SettleDelayMs;

        if (_hideWindow) await TaskbarButton.SetVisibleAsync(_browserProcess, _launchedAtUtc, visible: false);
    }

    // ── CDP-attach browser init (see the comment in InitializeAsync for why) ─────────────────

    /// <summary>
    /// Starts <paramref name="executablePath"/> as an ordinary OS process — not via Playwright's
    /// own launcher — with its own on-disk profile, then attaches Playwright to it over the
    /// Chrome DevTools Protocol. A persistent <c>--user-data-dir</c> means Cloudflare's clearance
    /// cookie (<c>cf_clearance</c>) survives across runs once earned, so only the first run (or
    /// the first run after it expires) actually has to clear the challenge at all.
    /// </summary>
    private async Task InitViaCdpAsync(string executablePath, ScraperOptions options, CancellationToken cancellationToken)
    {
        // A fresh, throwaway profile per session (deleted again in DisposeAsync). The old
        // single persistent profile accumulated cookies/localStorage/HTTP cache run after run,
        // and on one machine that state went bad — tomorrow/later dates returned nothing while
        // today still worked — and it only cleared on a different Windows account (a different
        // LocalAppData, so a different profile). A clean profile every run can't inherit that.
        // The one thing worth keeping from the old design, Cloudflare's cf_clearance cookie, is
        // carried across explicitly instead (see RestoreCloudflareClearanceAsync).
        PruneStaleProfiles();
        _profileDir = Path.Combine(ProfileRoot, "sessions", Guid.NewGuid().ToString("N"));
        var userDataDir = _profileDir;
        Directory.CreateDirectory(userDataDir);

        var port = FindFreeTcpPort();
        var psi = new ProcessStartInfo { FileName = executablePath, UseShellExecute = false };
        psi.ArgumentList.Add($"--remote-debugging-port={port}");
        psi.ArgumentList.Add($"--user-data-dir={userDataDir}");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        // Stop the browser from throttling/backgrounding/discarding the controlled tab. Without
        // these, a heavy race page can get its renderer discarded or the tab put to sleep, which
        // drops the CDP target mid-scrape ("Target page, context or browser has been closed").
        // NOTE: --disable-features must only ever appear ONCE on the command line — Chromium
        // only honors the last occurrence rather than merging repeats, so every disabled
        // feature has to be listed together here.
        //
        // msImplicitSignin/msSyncConsentUI: Windows' own signed-in account otherwise gets
        // auto-detected and Edge offers to sync that real account's browsing data (passwords,
        // history) into this profile — confirmed by testing: a "We are now syncing your
        // browsing data..." prompt appeared unprompted, naming the actual signed-in Microsoft
        // account. That's both a privacy problem (the user's real account/data linked into an
        // automation profile) and a reliability one (a browser-chrome overlay the page-level
        // Cloudflare detection below can't see or dismiss, since it isn't part of the page's
        // own DOM). --disable-sync (a separate flag, not a --disable-features entry) stops the
        // sync relationship itself.
        psi.ArgumentList.Add(
            "--disable-features=msEdgeWelcomeExperience,msFirstRunExperience,msSleepingTabs," +
            "IntensiveWakeUpThrottling,msImplicitSignin,msSyncConsentUI");
        psi.ArgumentList.Add("--disable-sync");
        psi.ArgumentList.Add("--disable-background-timer-throttling");
        psi.ArgumentList.Add("--disable-backgrounding-occluded-windows");
        psi.ArgumentList.Add("--disable-renderer-backgrounding");
        psi.ArgumentList.Add("--disable-dev-shm-usage");
        if (options.Headless)
        {
            psi.ArgumentList.Add("--headless=new");
        }
        else if (options.HideWindow)
        {
            // Same off-screen trick as the Playwright-launched path — still a real, visible-to-
            // Chromium window (so it isn't throttled like an actually-minimized one), just placed
            // off the desktop. It's moved on-screen only if Cloudflare needs a person to tick its
            // checkbox — see WaitForManualVerificationAsync.
            psi.ArgumentList.Add("--window-position=-32000,-32000");
        }
        else
        {
            psi.ArgumentList.Add("--start-maximized");
        }
        psi.ArgumentList.Add("about:blank");

        _browserProcess = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {executablePath}.");

        var endpoint = $"http://127.0.0.1:{port}";
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) })
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var version = await http.GetStringAsync($"{endpoint}/json/version");
                    if (!string.IsNullOrWhiteSpace(version)) break;
                }
                catch
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(executablePath)} DevTools endpoint did not become available within 30s.");
                    }
                    await Task.Delay(500, cancellationToken);
                }
            }
        }

        _cdpBrowser = await _playwright!.Chromium.ConnectOverCDPAsync(endpoint);
        _context = _cdpBrowser.Contexts.Count > 0 ? _cdpBrowser.Contexts[0] : await _cdpBrowser.NewContextAsync();
        await RestoreCloudflareClearanceAsync();
    }

    // ── Per-session profile housekeeping ─────────────────────────────────────────────────────

    private static string ProfileRoot => ScraperBrowserData.DefaultRoot;

    private static string ClearanceFilePath => Path.Combine(ProfileRoot, ScraperBrowserData.ClearanceFileName);

    private sealed record SavedCookie(string Name, string Value, string Domain, string Path, float Expires, bool HttpOnly, bool Secure);

    /// <summary>
    /// Removes profiles a crashed or force-killed run left behind (anything older than a day —
    /// younger ones may belong to another scraper instance still running — and a folder an
    /// active browser holds open simply fails to delete and is skipped), plus the old
    /// single-profile folders from before profiles were per-session.
    /// </summary>
    private static void PruneStaleProfiles()
    {
        try
        {
            var sessions = Path.Combine(ProfileRoot, "sessions");
            if (Directory.Exists(sessions))
            {
                foreach (var dir in Directory.GetDirectories(sessions))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromDays(1))
                    {
                        TryDeleteDirectory(dir);
                    }
                }
            }

            foreach (var legacy in new[] { "edge", "chrome" })
            {
                var dir = Path.Combine(ProfileRoot, legacy);
                if (Directory.Exists(dir)) TryDeleteDirectory(dir);
            }
        }
        catch { /* housekeeping only — never block a scrape on it */ }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { /* in use or already gone */ }
    }

    /// <summary>
    /// Loads the last session's cf_clearance cookie (if it hasn't expired) into the fresh
    /// profile so Cloudflare doesn't re-challenge on every run. It's tied by Cloudflare to the
    /// browser and IP, so if either changed (e.g. after a VPN rotation) it just gets ignored and
    /// the normal challenge handling takes over.
    /// </summary>
    private async Task RestoreCloudflareClearanceAsync()
    {
        try
        {
            if (!File.Exists(ClearanceFilePath)) return;
            var saved = JsonSerializer.Deserialize<List<SavedCookie>>(await File.ReadAllTextAsync(ClearanceFilePath));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var live = saved?.Where(c => c.Expires > now).Select(c => new Microsoft.Playwright.Cookie
            {
                Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path,
                Expires = c.Expires, HttpOnly = c.HttpOnly, Secure = c.Secure
            }).ToList();
            if (live is { Count: > 0 }) await _context!.AddCookiesAsync(live);
        }
        catch { /* a missing/corrupt clearance file just means a normal first-run challenge */ }
    }

    private async Task SaveCloudflareClearanceAsync()
    {
        try
        {
            if (_context is null) return;
            var cookies = (await _context.CookiesAsync(new[] { BaseUrl }))
                .Where(c => c.Name == "cf_clearance")
                .Select(c => new SavedCookie(c.Name, c.Value, c.Domain, c.Path, c.Expires, c.HttpOnly, c.Secure))
                .ToList();
            if (cookies.Count == 0) return;
            Directory.CreateDirectory(ProfileRoot);
            await File.WriteAllTextAsync(ClearanceFilePath, JsonSerializer.Serialize(cookies));
        }
        catch { /* best effort */ }
    }

    private static int FindFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Same candidate paths ScraperBrowserAvailability.IsEdgeInstalled checks for UI gating —
    // Edge isn't downloaded by Playwright, so availability just means checking its usual
    // install path.
    private static string? FindEdgeExecutablePath()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    // Unlike ScraperBrowserAvailability's "Chrome" (which means Playwright's bundled Chromium
    // download), this specifically looks for a real, separately-installed Google Chrome — the
    // CDP-attach trick only works against a genuinely, independently-launched browser process.
    // Falls back to the bundled Chromium in InitializeAsync when this isn't found.
    private static string? FindChromeExecutablePath()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string FormGuidePath(Discipline discipline) => discipline switch
    {
        Discipline.Horses => "horses",
        Discipline.Greyhounds => "greyhounds",
        Discipline.Harness => "harness",
        _ => throw new ArgumentOutOfRangeException(nameof(discipline), discipline, null)
    };

    /// <summary>
    /// Opens a page whose clock is Sydney's. The Playwright-launched paths get this from the
    /// context's TimezoneId, but the CDP-attach path reuses the browser's default context, which
    /// has no such option — so on a machine outside Sydney's timezone the page's "today" (and what
    /// Punters requests for a clicked date tab) silently followed the host clock instead, which is
    /// why tomorrow/later dates came back with no data on some computers while today still worked.
    /// </summary>
    private async Task<IPage> NewSydneyPageAsync()
    {
        var page = await _context!.NewPageAsync();
        if (_cdpBrowser is not null)
        {
            try
            {
                var session = await _context.NewCDPSessionAsync(page);
                await session.SendAsync("Emulation.setTimezoneOverride",
                    new Dictionary<string, object> { ["timezoneId"] = "Australia/Sydney" });
            }
            catch
            {
                // Best effort: without the override the scrape behaves as it did before.
            }
        }
        else if (_hideWindow && _firefoxLaunchedAt is null && _manualVerificationLock.CurrentCount > 0)
        {
            // Built-in Chromium opens a window per page, each with a taskbar button. (So does
            // Firefox, but its new windows open on-screen, so they keep theirs.)
            // Left alone while the user is being asked to verify, so theirs doesn't disappear.
            await TaskbarButton.SetVisibleAsync(_browserProcess, _launchedAtUtc, visible: false);
        }
        return page;
    }

    /// <summary>Loads <paramref name="url"/>, gets past the Cloudflare check if there is one, and
    /// waits for Punters' own app to start.</summary>
    private async Task OpenPageAsync(
        IPage page, string url, IProgress<string>? progress, string disciplineCode, CancellationToken cancellationToken)
    {
        try
        {
            await page.GotoAsync(url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = _navigationTimeoutMs
            });

            cancellationToken.ThrowIfCancellationRequested();
            await WaitForCloudflareIfPresentAsync(page, progress, disciplineCode, cancellationToken);
            await page.WaitForTimeoutAsync(_settleDelayMs);
            if (await WaitForNuxtAppAsync(page)) return;

            // The check can appear a moment after the page loads, too late for the look above.
            if (!await IsCloudflareChallengeAsync(page)) return;
            await WaitForCloudflareIfPresentAsync(page, progress, disciplineCode, cancellationToken);
            await WaitForNuxtAppAsync(page);
        }
        catch (PlaywrightException ex) when (page.IsClosed || ex.Message.Contains("has been closed"))
        {
            throw new PuntersScrapeException(
                "The scraper's browser was closed or stopped working before the page finished loading. " +
                $"Leave its window open while scraping. Browser: {_browserName}.", ex);
        }
    }

    public async Task<ScrapeResult> ScrapeMeetingsAsync(
        Discipline discipline,
        DateOnly startDate,
        DateOnly? endDate = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_context is null)
            throw new InvalidOperationException($"Call {nameof(InitializeAsync)} before scraping.");

        if (endDate is { } explicitEnd && explicitEnd != startDate)
        {
            throw new PuntersScrapeException(
                "Only single-day scraping is currently supported: Punters' own UI presents one " +
                "day at a time (via date tabs), so there is no single request that covers a range. " +
                "Call ScrapeMeetingsAsync once per day instead.");
        }

        var page = await NewSydneyPageAsync();
        try
        {
            var formGuideUrl = $"{BaseUrl}/form-guide/{FormGuidePath(discipline)}/";
            progress?.Report($"[P-{discipline.Code()}] Opening {formGuideUrl} ...");

            await OpenPageAsync(page, formGuideUrl, progress, discipline.Code(), cancellationToken);

            // "Today" here must be Sydney's calendar day (the browser context's TimezoneId, set
            // in InitializeAsync), not the host machine's local date — Punters' date tabs
            // ("Tomorrow", weekday names, ...) are labeled relative to Sydney's clock, and a
            // scraper running in any other timezone can otherwise be a day off whenever the two
            // calendars don't currently agree (e.g. host machine already into tomorrow while
            // Sydney is still "today", or vice versa), landing on the wrong tab label entirely.
            var todayStr = await page.EvaluateAsync<string>("""
                () => {
                    const d = new Date();
                    const p = n => String(n).padStart(2, '0');
                    return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`;
                }
                """);
            var today = DateOnly.Parse(todayStr);
            var dayOffset = startDate.DayNumber - today.DayNumber;

            string bodyJson;
            if (dayOffset == 0)
            {
                bodyJson = await ReadEmbeddedMeetingsAsync(page);
            }
            else
            {
                if (dayOffset < -MaxTabDaysBack || dayOffset > MaxTabDaysAhead)
                {
                    throw new PuntersScrapeException(
                        $"{startDate:yyyy-MM-dd} is {(dayOffset < 0 ? $"{-dayOffset} day(s) in the past" : $"{dayOffset} days ahead")}, " +
                        $"which is outside Punters' named date tabs (Yesterday, Today + {MaxTabDaysAhead} days ahead).");
                }

                var tabLabel = dayOffset switch
                {
                    -1 => "Yesterday",
                    1 => "Tomorrow",
                    _ => startDate.ToDateTime(TimeOnly.MinValue).DayOfWeek.ToString()
                };
                progress?.Report($"[P-{discipline.Code()}] Clicking the '{tabLabel}' date tab ...");
                var tab = page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { Name = tabLabel, Exact = true });
                var usingFallbackTab = false;
                if (await tab.CountAsync() == 0)
                {
                    // Punters doesn't always render a named tab for every day in its date-tab
                    // window — confirmed live: Wednesday 2026-09-30 had no tab at all (Tomorrow
                    // was immediately followed by Thursday), yet that same Wednesday had plenty of
                    // its own meetings (5 Australian, plus Cambridge NZ/Fairview ZA internationally)
                    // once actually looked for — so a missing tab does NOT mean an empty day, just
                    // that Punters isn't exposing a dedicated one for it (why is unclear — this
                    // doesn't try to guess). That day's meetings were still sitting in the payload
                    // fetched by clicking the PREVIOUS existing tab (Tomorrow), so instead of giving
                    // up, fall back to the nearest earlier tab and let ReadFreshTabMeetingsAsync
                    // pick out just the meetings actually dated startDate from whatever that tab's
                    // payload turns out to hold.
                    var fallbackOffset = dayOffset - 1;
                    var fallbackLabel = fallbackOffset switch
                    {
                        -1 => "Yesterday",
                        1 => "Tomorrow",
                        _ => startDate.AddDays(-1).ToDateTime(TimeOnly.MinValue).DayOfWeek.ToString()
                    };

                    // fallbackOffset == 0 ("Today") is deliberately not handled here — Today's
                    // data comes from a completely different mechanism (the embedded SSR Apollo
                    // cache, not this click-a-tab-and-read-the-payload flow), and there's no
                    // evidence yet that Punters ever actually skips the Tomorrow tab the same way
                    // it skips a plain weekday — so this doesn't try to guess how that would work.
                    if (fallbackOffset == 0 || fallbackOffset < -MaxTabDaysBack)
                    {
                        throw new PuntersScrapeException(
                            $"Could not find a '{tabLabel}' date tab on {formGuideUrl}, and there's no earlier tab " +
                            "left to fall back to. Punters may have changed its date-tab labels/layout since this " +
                            "was written.");
                    }

                    var fallbackTab = page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { Name = fallbackLabel, Exact = true });
                    if (await fallbackTab.CountAsync() == 0)
                    {
                        throw new PuntersScrapeException(
                            $"Could not find a '{tabLabel}' date tab (or its fallback, '{fallbackLabel}') on " +
                            $"{formGuideUrl}. Punters may have changed its date-tab labels/layout since this was written.");
                    }

                    progress?.Report(
                        $"[P-{discipline.Code()}] No '{tabLabel}' date tab on {formGuideUrl} — falling back to " +
                        $"the '{fallbackLabel}' tab and keeping only its {startDate:yyyy-MM-dd}-dated meetings.");
                    tab = fallbackTab;
                    usingFallbackTab = true;
                }

                // Snapshot BEFORE clicking: clicking a date tab does not update the Apollo cache
                // ReadEmbeddedMeetingsAsync reads (confirmed by diffing it before/after) — the
                // fresh data instead lands under a brand-new, unpredictable content-hash key in
                // Nuxt's own payload, findable only by noticing it wasn't there before the click.
                // A single click can silently do nothing on slower machines (the tab bar can be
                // visible before Vue has hydrated its click handler, or the payload request can
                // outlast the wait) — which surfaced as "No fresh meetings payload appeared" for
                // tomorrow/later dates only (today never clicks a tab). So re-snapshot, re-click
                // and re-wait a couple of times before giving up.
                const int maxTabClickAttempts = 3;
                bodyJson = string.Empty;
                for (var attempt = 1; attempt <= maxTabClickAttempts; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var keysBeforeClick = await GetNuxtPayloadDataKeysAsync(page);

                    // Punters' own lazy-loaded promo banner/modal frequently ends up sitting
                    // visually on top of the tab bar (it starts as a zero-height placeholder and
                    // expands once its ad content loads), which both blocks a normal click
                    // (endless "intercepts pointer events" retries against it, since the tab itself
                    // also carries "disable-pointer-events" — Punters' own click handling clearly
                    // works around that via something other than a plain simulated click) and
                    // silently hijacks a Force click into "clicking" the banner instead of the tab
                    // (Force still clicks at screen coordinates, and the banner is what's actually
                    // there). Removing it outright sidesteps both failure modes at once.
                    await page.EvaluateAsync("() => { const b = document.querySelector('.np-web-widget-campaign-modal'); if (b) b.remove(); }");

                    await tab.First.ClickAsync(new LocatorClickOptions { Timeout = 10_000 });

                    bodyJson = await ReadFreshTabMeetingsAsync(
                        page, keysBeforeClick, startDate, filterMeetingsToExactDate: usingFallbackTab,
                        timeoutMs: 15_000 + (attempt - 1) * 10_000);

                    if (!bodyJson.Contains("No fresh meetings payload appeared", StringComparison.Ordinal)
                        || attempt == maxTabClickAttempts)
                        break;

                    progress?.Report(
                        $"[P-{discipline.Code()}] No data after clicking '{tabLabel}' (attempt {attempt}/{maxTabClickAttempts}) — retrying ...");
                    await page.WaitForTimeoutAsync(_settleDelayMs);
                }
            }

            using var doc = JsonDocument.Parse(bodyJson);
            if (doc.RootElement.TryGetProperty("error", out var errorProp))
            {
                throw new PuntersScrapeException(
                    $"Could not read meetings from {formGuideUrl}: {errorProp.GetString()}");
            }

            var response = JsonSerializer.Deserialize<GroupedMeetingsPayload>(bodyJson, ScraperJsonOptions.Deserialize)
                ?? throw new PuntersScrapeException("Could not parse Punters meetings response (empty result).");

            var groups = response.Data?.MeetingsGrouped ?? new List<MeetingGroup>();
            progress?.Report(
                $"[P-{discipline.Code()}] Received {groups.Sum(g => g.Meetings.Count)} meeting(s) " +
                $"across {groups.Count} group(s).");

            return new ScrapeResult
            {
                Discipline = discipline,
                StartDate = startDate,
                EndDate = startDate,
                ScrapedAtUtc = DateTimeOffset.UtcNow,
                MeetingsGrouped = groups
            };
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    public async Task<RaceDetail> ScrapeRaceAsync(
        Discipline discipline,
        Meeting meeting,
        RaceEvent raceEvent,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_context is null)
            throw new InvalidOperationException($"Call {nameof(InitializeAsync)} before scraping.");

        if (string.IsNullOrEmpty(meeting.Slug) || string.IsNullOrEmpty(raceEvent.Slug))
        {
            throw new PuntersScrapeException(
                "Meeting/race slug is missing — pass in the Meeting/RaceEvent objects returned by " +
                $"{nameof(ScrapeMeetingsAsync)}, not hand-built ones.");
        }

        var raceUrl = $"{BaseUrl}/form-guide/{FormGuidePath(discipline)}/{meeting.Slug}/{raceEvent.Slug}/";

        var page = await NewSydneyPageAsync();
        try
        {
            progress?.Report(
                $"[P-{discipline.Code()}] Opening race {raceEvent.EventNumber} ({meeting.Name}): {raceUrl} ...");

            await OpenPageAsync(page, raceUrl, progress, discipline.Code(), cancellationToken);

            var json = await ExtractRaceDetailAsync(page);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var errorProp))
            {
                throw new PuntersScrapeException(
                    $"Could not extract race detail from {raceUrl}: {errorProp.GetString()}");
            }

            var detail = JsonSerializer.Deserialize<RaceDetail>(json, ScraperJsonOptions.Deserialize)
                ?? throw new PuntersScrapeException("Could not parse race detail (empty result).");

            // Overwrite the meeting-list's native-currency prize money with the true AUD figure
            // Punters itself computes (this race's own "Prize Money" popover) — see the comment
            // on racePrizeMoneyAud/prizeMoneyBreakdownAud in ExtractRaceDetailAsync. raceEvent is
            // the same object living in meeting.Events, so this is visible to the caller too.
            if (doc.RootElement.TryGetProperty("racePrizeMoneyAud", out var audProp)
                && audProp.ValueKind == JsonValueKind.Number)
            {
                raceEvent.RacePrizeMoney = audProp.GetDouble();
                raceEvent.RacePrizeMoneyUnit = "AUD";
            }

            if (doc.RootElement.TryGetProperty("prizeMoneyBreakdownAud", out var breakdownProp)
                && breakdownProp.ValueKind == JsonValueKind.Array)
            {
                raceEvent.PrizeMoney = breakdownProp.EnumerateArray()
                    .Select(p => new PrizeMoneyEntry
                    {
                        Position = p.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.String
                            ? pos.GetString() : null,
                        Value = p.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.Number
                            ? val.GetDouble() : (double?)null
                    })
                    .ToList();
            }

            // Parallel to detail.Runners — each runner's raw selection id, only used below to
            // match it up with its getFullFormsBySelectionIds response (see ExtractRaceDetailAsync
            // and ScrapeFullFormsAsync).
            var runnerSelectionIds = doc.RootElement.TryGetProperty("runners", out var runnersProp)
                && runnersProp.ValueKind == JsonValueKind.Array
                    ? runnersProp.EnumerateArray()
                        .Select(r => r.TryGetProperty("selectionId", out var sid) && sid.ValueKind == JsonValueKind.String
                            ? sid.GetString() : null)
                        .ToList()
                    : new List<string?>();

            var fullForms = await ScrapeFullFormsAsync(page, runnerSelectionIds.Count(id => id != null), progress, discipline);

            for (var i = 0; i < detail.Runners.Count; i++)
            {
                var runner = detail.Runners[i];
                runner.Discipline = discipline.Code();

                // Punters carries a real free-text silk description (racingColours) for almost
                // every runner, so this image-based fallback should rarely actually fire — kept
                // for the rare cases where it's missing.
                if (string.IsNullOrEmpty(runner.SilkColourText) && !string.IsNullOrEmpty(runner.SilkImageUrl))
                {
                    runner.SilkColourText = await SilkSvgDescriber.DescribeAsync(runner.SilkImageUrl);
                }

                // Overwrite the single lastRun-derived entry with up to 5 real, distinct past
                // runs, if we managed to capture this runner's full-form response.
                var selectionId = i < runnerSelectionIds.Count ? runnerSelectionIds[i] : null;
                if (selectionId != null && fullForms.TryGetValue(selectionId, out var forms) && forms.Count > 0)
                {
                    var pastRuns = new List<PastRun>();
                    var seenRaceKeys = new HashSet<string>();
                    foreach (var form in forms)
                    {
                        var mapped = MapPastRunFromForm(form);

                        // Punters' full-form feed occasionally lists the same underlying race
                        // twice — once with full detail, once as a sparser duplicate under a
                        // slightly different course/date spelling (e.g. "Epsom Downs"/2026-07-02
                        // vs "Epsom"/2026-07-01 for the same race). Course/date aren't a safe
                        // dedup key, and even the margin can round differently between the two
                        // (18.5L vs 18.75L) — but the runner's own finish position plus the
                        // winner/2nd/3rd/SP have matched exactly on every duplicate pair seen.
                        var key = string.Join('|', mapped.FinishPosition, mapped.WinnerName,
                            mapped.SecondName, mapped.ThirdName, mapped.StartingPrice);
                        if (!seenRaceKeys.Add(key)) continue;

                        pastRuns.Add(mapped);
                        if (pastRuns.Count == 5) break;
                    }

                    if (pastRuns.Count > 0)
                    {
                        runner.PastRuns = pastRuns;
                        runner.LastRun = pastRuns[0].Date;
                    }
                }
            }

            progress?.Report(
                $"[P-{discipline.Code()}] Race {raceEvent.EventNumber} ({meeting.Name}): {detail.Runners.Count} runner(s).");

            return detail;
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>
    /// Each runner's last 5+ starts (beyond the single lastRun ExtractRaceDetailAsync already
    /// has) come from a getFullFormsBySelectionIds query, fired one-per-runner by Punters' own
    /// page code — but only once that runner's row scrolls into view (confirmed empirically: with
    /// no scrolling at all, none of these requests fire, no matter how long you wait). This clicks
    /// the page's own "Show All Form" button, then sweeps down the page via window.scrollBy with a
    /// real pause between each step, polling window.scrollY/scrollHeight for progress.
    ///
    /// This used to scroll via Playwright's Mouse.WheelAsync, but that stopped moving the page at
    /// all in this off-screen/automated window (window.scrollY stayed at exactly 0 for the entire
    /// 60s deadline regardless of cursor position — confirmed by direct testing) — window.scrollBy
    /// is what actually works now. scrollIntoViewIfNeeded() (which jumps straight there) and large
    /// scroll steps (which can hop clean over a row between polls) both missed rows in earlier
    /// testing, hence the small-step-with-pause approach rather than one big jump.
    ///
    /// Also worth noting: Punters now serves every GraphQL operation from one shared endpoint
    /// (api.punters.com.au/racing, operation name as a URL query parameter) rather than a
    /// distinct path per query, so this matches loosely on host and validates the actual operation
    /// by response shape (a "competitorForms" array) rather than an exact URL substring.
    ///
    /// Reads back the real responses Playwright observes rather than replaying the request
    /// ourselves (api.punters.com.au rejects requests it doesn't recognize as coming from the real
    /// page — see the class doc comment; confirmed by testing an equivalent in-page fetch() call
    /// directly, which was rejected outright).
    ///
    /// Best-effort like <see cref="SilkSvgDescriber"/>: if the button isn't there, or some
    /// runners' requests never arrive before the overall deadline, those runners simply keep the
    /// single lastRun entry ExtractRaceDetailAsync already gave them.
    /// </summary>
    private static async Task<Dictionary<string, List<JsonElement>>> ScrapeFullFormsAsync(
        IPage page, int expectedRunnerCount, IProgress<string>? progress, Discipline discipline)
    {
        var formsBySelectionId = new Dictionary<string, List<JsonElement>>();
        if (expectedRunnerCount == 0) return formsBySelectionId;

        async void OnResponse(object? _, IResponse response)
        {
            if (!response.Url.Contains("api.punters.com.au")) return;
            try
            {
                var body = await response.TextAsync();
                using var responseDoc = JsonDocument.Parse(body);
                if (!responseDoc.RootElement.TryGetProperty("data", out var dataEl)) return;
                if (!dataEl.TryGetProperty("competitorForms", out var cfEl) || cfEl.ValueKind != JsonValueKind.Array) return;

                foreach (var cf in cfEl.EnumerateArray())
                {
                    if (!cf.TryGetProperty("selectionId", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                    if (!cf.TryGetProperty("forms", out var formsEl) || formsEl.ValueKind != JsonValueKind.Array) continue;

                    formsBySelectionId[idEl.GetString()!] = formsEl.EnumerateArray().Select(f => f.Clone()).ToList();
                }
            }
            catch
            {
                // Best-effort: a malformed/partial response just leaves that runner without full form.
            }
        }

        page.Response += OnResponse;
        try
        {
            // The 'Show All Form' widget sometimes hasn't finished mounting on the very first
            // attempt (observed as an all-or-nothing failure: 0/N runners captured, unrelated to
            // any specific runner) — a second attempt after a longer settle almost always succeeds
            // where the first didn't, so retry once before giving up entirely.
            const int maxAttempts = 2;
            for (var attempt = 1; attempt <= maxAttempts && formsBySelectionId.Count < expectedRunnerCount; attempt++)
            {
                await page.EvaluateAsync("() => { const b = document.querySelector('.np-web-widget-campaign-modal'); if (b) b.remove(); }");

                if (attempt > 1)
                {
                    progress?.Report($"[P-{discipline.Code()}] Retrying full-form capture (attempt {attempt}/{maxAttempts})...");
                    await page.WaitForTimeoutAsync(2000);
                }

                var showAllButton = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Show All Form", Exact = true });
                if (await showAllButton.CountAsync() == 0)
                {
                    if (attempt == maxAttempts)
                    {
                        progress?.Report($"[P-{discipline.Code()}] No 'Show All Form' button found; keeping each runner's single last run.");
                    }
                    continue;
                }

                await showAllButton.First.ClickAsync(new LocatorClickOptions { Timeout = 10_000 });
                await page.WaitForTimeoutAsync(500);

                var overallDeadline = DateTime.UtcNow.AddSeconds(60);
                while (formsBySelectionId.Count < expectedRunnerCount && DateTime.UtcNow < overallDeadline)
                {
                    await page.EvaluateAsync("() => window.scrollTo(0, 0)");
                    await page.WaitForTimeoutAsync(300);

                    var atBottom = false;
                    while (!atBottom && formsBySelectionId.Count < expectedRunnerCount && DateTime.UtcNow < overallDeadline)
                    {
                        await page.EvaluateAsync("() => window.scrollBy(0, 600)");
                        await page.WaitForTimeoutAsync(350);
                        atBottom = await page.EvaluateAsync<bool>(
                            "() => (window.innerHeight + window.scrollY) >= document.body.scrollHeight - 10");
                    }
                }

                // Let any request that's already in flight land before we move on.
                await page.WaitForTimeoutAsync(1000);
            }

            if (formsBySelectionId.Count < expectedRunnerCount)
            {
                progress?.Report(
                    $"[P-{discipline.Code()}] Only got full form for {formsBySelectionId.Count}/{expectedRunnerCount} " +
                    "runner(s); the rest keep their single last run.");
            }
        }
        finally
        {
            page.Response -= OnResponse;
        }

        return formsBySelectionId;
    }

    /// <summary>
    /// Maps one entry from getFullFormsBySelectionIds' forms[] (see
    /// <see cref="ScrapeFullFormsAsync"/>) into the same <see cref="PastRun"/> shape used for the
    /// single-run lastRun fallback in ExtractRaceDetailAsync. This endpoint's shape differs from
    /// selection.lastRun — barrier and starting price are embedded in a free-text summaryMarkup
    /// string rather than dedicated numeric fields, so they're pulled out with a regex; jockey
    /// name for the runner's own run isn't exposed at all here either, matching the existing
    /// lastRun mapping (which also leaves it null).
    /// </summary>
    private static PastRun MapPastRunFromForm(JsonElement f)
    {
        string? GetStr(string prop) => f.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? GetInt(string prop) => f.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
        double? GetDouble(string prop) => f.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        bool GetBool(string prop) => f.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

        string? summaryMarkup = null;
        string? winnerName = null, secondName = null, thirdName = null;
        if (f.TryGetProperty("formLine", out var formLine) && formLine.ValueKind == JsonValueKind.Object)
        {
            summaryMarkup = formLine.TryGetProperty("summaryMarkup", out var sm) && sm.ValueKind == JsonValueKind.String
                ? sm.GetString() : null;

            if (formLine.TryGetProperty("places", out var placesEl) && placesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in placesEl.EnumerateArray())
                {
                    var pos = p.TryGetProperty("finishPosition", out var pv) && pv.ValueKind == JsonValueKind.Number ? pv.GetInt32() : (int?)null;
                    var name = p.TryGetProperty("competitorName", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() : null;
                    if (pos == 1) winnerName = name;
                    else if (pos == 2) secondName = name;
                    else if (pos == 3) thirdName = name;
                }
            }
        }

        string? barrier = null;
        string? startingPrice = null;
        if (summaryMarkup != null)
        {
            var barrierMatch = Regex.Match(summaryMarkup, @"Barrier:\s*(\d+)");
            if (barrierMatch.Success) barrier = barrierMatch.Groups[1].Value;

            var spMatch = Regex.Match(summaryMarkup, @"SP\s*\$([\d.]+)");
            if (spMatch.Success) startingPrice = "$" + spMatch.Groups[1].Value;
        }

        var trackCondition = GetStr("trackCondition");
        var trackConditionRating = GetStr("trackConditionRating");
        var margin = GetDouble("margin");
        var eventDistance = GetInt("eventDistance");
        var finishPosition = GetInt("finishPosition");

        return new PastRun
        {
            Type = GetBool("isTrial") ? "TRIAL" : "RACE",
            FinishPosition = finishPosition,
            Starters = GetInt("eventStarters"),
            RaceNumber = GetInt("eventNumber"),
            Course = GetStr("meetingName"),
            Date = GetStr("meetingDate"),
            Distance = eventDistance != null ? $"{eventDistance}m" : null,
            RaceName = GetStr("eventNameForm") ?? GetStr("eventNameNews"),
            StartingPrice = startingPrice,
            JockeyName = null,
            WinnerName = winnerName,
            SecondName = secondName,
            ThirdName = thirdName,
            LengthsBehind = margin != null ? $"{margin}L" : null,
            TrackCondition = trackCondition != null && trackConditionRating != null
                ? $"{trackCondition} {trackConditionRating}" : trackCondition,
            EventClass = null,
            FinishTime = GetStr("finishTime"),
            BarrierPosition = barrier,
            RunDetail = GetStr("videoComment") ?? GetStr("videoNote"),
            RaceResult = new RaceResultRef { HorseName = null, Position = finishPosition }
        };
    }

    public async Task<List<RaceDetail>> ScrapeRacesForMeetingAsync(
        Discipline discipline,
        Meeting meeting,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<RaceDetail>();
        foreach (var raceEvent in meeting.Events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results.Add(await ScrapeRaceAsync(discipline, meeting, raceEvent, progress, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress?.Report(
                    $"[P-{discipline.Code()}] Race {raceEvent.EventNumber} ({meeting.Name}) failed, skipping: {ex.Message}");
            }
        }

        return results;
    }

    /// <summary>DTO purely for deserializing the shape <see cref="ReadEmbeddedMeetingsAsync"/> builds
    /// on the JS side — never sent anywhere, just a typed stepping stone to <see cref="ScrapeResult"/>.</summary>
    private sealed class GroupedMeetingsPayload
    {
        public GroupedMeetingsData? Data { get; set; }
    }

    private sealed class GroupedMeetingsData
    {
        public List<MeetingGroup>? MeetingsGrouped { get; set; }
    }

    // ── Cloudflare challenge handling ──────────────────────────────────────────
    // Ported from a sibling scraper (PunterWebScraper) that already solved this exact problem
    // against this exact site. Detection here only ever checks for the challenge's *presence*
    // (title/body text/known selectors) — it never tries to reach into the Turnstile widget
    // itself, since InitializeAsync/InitViaCdpAsync's CDP-attach approach is what actually gets
    // the challenge to validate; this is just the wait-and-retry loop around that.

    /// <summary>
    /// Detects the Cloudflare interstitial by its page title and well-known challenge markers.
    /// Deliberately conservative (returns false rather than throwing) on any evaluation failure —
    /// a navigation in flight or a not-yet-ready page just means "unknown, let the caller retry".
    /// </summary>
    private static async Task<bool> IsCloudflareChallengeAsync(IPage page)
    {
        try
        {
            var title = await page.TitleAsync();
            if (title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Attention Required", StringComparison.OrdinalIgnoreCase))
                return true;

            return await page.EvaluateAsync<bool>("""
                () => {
                    const text = document.body ? document.body.innerText : '';
                    if (/just checking your browser|checking if the site connection is secure|verify you are human/i.test(text)) return true;
                    return !!document.querySelector('#challenge-form, #cf-challenge-running, .cf-turnstile, iframe[src*="challenges.cloudflare.com"]');
                }
                """);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Cloudflare Turnstile's checkbox lives inside a *closed* shadow root — confirmed by
    /// testing: neither a plain DOM query nor Playwright's own shadow-piercing locator engine
    /// can find anything inside it, even though the underlying challenges.cloudflare.com frame
    /// is definitely there (Playwright's frame tracking works at the browsing-context level,
    /// which a closed shadow root can't hide). That means no selector, in any tool, can target
    /// the checkbox directly — the only way in is a real mouse click at its actual on-screen
    /// position. <c>#w</c> — the div Punters' own challenge page renders the widget into — sits
    /// in the page's own light DOM (not shadowed), so its bounding box gives real, reliable
    /// coordinates to click within. There's no way to tell from outside the shadow root whether
    /// it's currently showing the inert "Verifying..." spinner or the actual checkbox (both
    /// occupy the same box), so a click landing on the spinner is just a harmless no-op — the
    /// caller re-attempts this periodically rather than treating one attempt as definitive.
    /// </summary>
    private static async Task TryClickCloudflareCheckboxAsync(IPage page, CancellationToken cancellationToken)
    {
        var widget = page.Locator("#w");
        if (await widget.CountAsync() == 0) return;

        var box = await widget.BoundingBoxAsync();
        if (box is not { Height: > 20 }) return;

        cancellationToken.ThrowIfCancellationRequested();

        // Click near the checkbox's left edge (vertically centered) rather than dead center of
        // the whole widget box, which is mostly label text rather than checkbox.
        var targetX = box.X + 20;
        var targetY = box.Y + box.Height / 2;

        await page.Mouse.MoveAsync((float)targetX - 30, (float)targetY - 10);
        await page.WaitForTimeoutAsync(Random.Shared.Next(150, 350));
        await page.Mouse.MoveAsync((float)targetX, (float)targetY);
        await page.WaitForTimeoutAsync(Random.Shared.Next(250, 500));
        await page.Mouse.DownAsync();
        await page.WaitForTimeoutAsync(Random.Shared.Next(60, 140));
        await page.Mouse.UpAsync();
    }

    /// <summary>
    /// Polls until the interstitial goes away or <paramref name="deadline"/> is hit, clicking the
    /// checkbox (see TryClickCloudflareCheckboxAsync) every ~8 seconds along the way.
    /// </summary>
    private static async Task WaitForCloudflareToClearAsync(IPage page, DateTime deadline, CancellationToken cancellationToken)
    {
        var nextClickAttempt = DateTime.MinValue; // click immediately on the first iteration

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (DateTime.UtcNow >= nextClickAttempt)
            {
                await TryClickCloudflareCheckboxAsync(page, cancellationToken);
                nextClickAttempt = DateTime.UtcNow.AddSeconds(8);
            }

            await page.WaitForTimeoutAsync(2_000);
            if (!await IsCloudflareChallengeAsync(page))
            {
                await page.WaitForTimeoutAsync(1_500); // let the real page render
                return;
            }
        }
    }

    /// <summary>
    /// Gives a challenge a short while to clear by itself, then hands it to the user: the browser
    /// window is brought on-screen so they can tick the checkbox. Headless runs have no window to
    /// show, so they only get the wait-and-reload attempts. If the challenge never clears this
    /// just returns, and the caller's own diagnostics report the stuck page.
    /// </summary>
    private async Task WaitForCloudflareIfPresentAsync(
        IPage page, IProgress<string>? progress, string disciplineCode, CancellationToken cancellationToken)
    {
        const int headlessAttempts = 3;
        var detectedAt = DateTime.UtcNow;

        for (var attempt = 1; attempt <= (_headless ? headlessAttempts : 1); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await IsCloudflareChallengeAsync(page)) return;

            if (attempt > 1)
            {
                progress?.Report($"[P-{disciplineCode}] Challenge still up — reloading and retrying...");
                await ReloadAsync(page);
            }

            progress?.Report($"[P-{disciplineCode}] Cloudflare challenge detected (attempt {attempt}) — waiting for it to clear...");
            var deadline = DateTime.UtcNow.AddSeconds(_headless ? 90 : 20);
            await WaitForCloudflareToClearAsync(page, deadline, cancellationToken);
        }

        if (_headless || !await IsCloudflareChallengeAsync(page)) return;

        await _manualVerificationLock.WaitAsync(cancellationToken);
        try
        {
            // Another tab was verified while this one waited: a reload picks up its clearance.
            if (_lastManualVerificationUtc > detectedAt)
            {
                await ReloadAsync(page);
                await page.WaitForTimeoutAsync(1_500);
                if (!await IsCloudflareChallengeAsync(page)) return;
            }

            await WaitForManualVerificationAsync(page, progress, disciplineCode, cancellationToken);
        }
        finally
        {
            _manualVerificationLock.Release();
        }
    }

    /// <summary>
    /// Shows the browser window and waits for the user to complete the check. Nothing here clicks
    /// or reloads the page, since either would interrupt someone partway through it.
    /// </summary>
    private async Task WaitForManualVerificationAsync(
        IPage page, IProgress<string>? progress, string disciplineCode, CancellationToken cancellationToken)
    {
        await SetWindowOnScreenAsync(page, true, cancellationToken);
        try
        {
            progress?.Report(
                $"[P-{disciplineCode}] ACTION NEEDED: tick \"Verify you are human\" in the browser window that just opened. " +
                "Scraping continues by itself afterwards (waiting up to 5 minutes).");
            _onManualVerificationNeeded?.Invoke();

            var deadline = DateTime.UtcNow.AddMinutes(5);
            var clearChecks = 0;
            DateTime? refusedSince = null;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await page.WaitForTimeoutAsync(1_000);

                // Twice in a row, because the check also reads as "not a challenge" for a moment
                // while the page is navigating.
                clearChecks = await IsCloudflareChallengeAsync(page) ? 0 : clearChecks + 1;
                if (clearChecks == 0 && await IsWindowOffScreenAsync(page))
                {
                    // Seen once in testing: the window was still off-screen after being shown,
                    // which would leave the user with nothing to click.
                    await SetWindowOnScreenAsync(page, true, cancellationToken);
                }

                // Cloudflare can refuse the browser outright, and then waiting longer is pointless.
                // Leave time for the user to refresh the page and try once more, as it suggests.
                if (await GetCloudflareRefusalCodeAsync(page) is { } code)
                {
                    if (refusedSince is null)
                    {
                        refusedSince = DateTime.UtcNow;
                        progress?.Report(
                            $"[P-{disciplineCode}] Verification failed (code {code}). Press F5 in the browser window to try once more.");
                    }
                    else if (DateTime.UtcNow - refusedSince > TimeSpan.FromSeconds(30))
                    {
                        throw new PuntersScrapeException(
                            $"Cloudflare refused this browser (code {code}), so Punters could not be opened. " +
                            $"Browser: {_browserName}.");
                    }
                }
                else
                {
                    refusedSince = null;
                }

                if (clearChecks < 2) continue;

                _lastManualVerificationUtc = DateTime.UtcNow;
                await SaveCloudflareClearanceAsync();
                progress?.Report($"[P-{disciplineCode}] Verified — continuing...");
                return;
            }

            progress?.Report($"[P-{disciplineCode}] Nobody completed the Cloudflare check within 5 minutes.");
        }
        finally
        {
            // Not the caller's token: the window should be hidden again on Stop as well.
            await SetWindowOnScreenAsync(page, false, CancellationToken.None);
        }
    }

    /// <summary>The error code on Punters' "Verification failed (600010)" page, or null when it
    /// isn't showing one.</summary>
    private static async Task<string?> GetCloudflareRefusalCodeAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string?>(
                "() => (document.body?.innerText.match(/verification failed \\((\\d+)\\)/i) || [])[1] ?? null");
        }
        catch { return null; /* navigating or closed */ }
    }

    private static async Task<bool> IsWindowOffScreenAsync(IPage page)
    {
        try { return await page.EvaluateAsync<int>("() => window.screenX") < -10_000; }
        catch { return false; /* navigating or closed */ }
    }

    private static Task ReloadAsync(IPage page) => page.ReloadAsync(new PageReloadOptions
    {
        WaitUntil = WaitUntilState.DOMContentLoaded,
        Timeout = 60_000
    });

    /// <summary>
    /// Moves a hidden browser window onto the desktop, or back off it. Does nothing to the
    /// position when the window was never hidden (HideWindow=false).
    /// </summary>
    private async Task SetWindowOnScreenAsync(IPage page, bool onScreen, CancellationToken cancellationToken)
    {
        try
        {
            if (_hideWindow && _firefoxLaunchedAt is { } launchedAt)
            {
                await OffScreenWindowMover.TryMoveAsync(
                    "firefox", launchedAt, TimeSpan.FromSeconds(5), onScreen, cancellationToken);
            }
            else if (_hideWindow)
            {
                var session = await _context!.NewCDPSessionAsync(page);
                try
                {
                    var window = await session.SendAsync("Browser.getWindowForTarget");
                    var position = onScreen ? 60 : -32000;
                    await session.SendAsync("Browser.setWindowBounds", new Dictionary<string, object>
                    {
                        ["windowId"] = window!.Value.GetProperty("windowId").GetInt32(),
                        ["bounds"] = new Dictionary<string, object> { ["left"] = position, ["top"] = position }
                    });
                }
                finally
                {
                    await session.DetachAsync();
                }
            }

            if (_hideWindow) await TaskbarButton.SetVisibleAsync(_browserProcess, _launchedAtUtc, visible: onScreen);
            if (onScreen) await page.BringToFrontAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The window may already be closed; the wait loop or the caller reports that.
        }
    }

    /// <summary>
    /// Bot-detection interstitials ("Checking your browser... this should only take a moment")
    /// are far more likely to greet a datacenter/cloud server IP than a residential one, and —
    /// unlike an outright block — normally auto-resolve and redirect to the real page within a
    /// few seconds once their own JS challenge completes. The fixed settle delay elsewhere is
    /// tuned for the normal case and isn't long enough for that; this polls for the real Nuxt
    /// app to actually mount before giving up, so a slow-but-solvable challenge doesn't get
    /// mistaken for a hard failure. If it never mounts (a genuinely blocked/rate-limited IP,
    /// or Punters changed something structurally), this simply times out and the existing
    /// error path reports whatever page actually ended up loaded.
    /// </summary>
    private static async Task<bool> WaitForNuxtAppAsync(IPage page, int timeoutMs = 20_000)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "() => { const el = document.getElementById('__nuxt'); return !!(el && el.__vue_app__); }",
                new PageWaitForFunctionOptions { Timeout = timeoutMs, PollingInterval = 500 });
            return true;
        }
        catch (TimeoutException)
        {
            // Swallowed deliberately: the caller's own extraction script still runs afterwards
            // and reports a proper diagnostic (page title/URL/body snippet) if the app never
            // mounted, rather than failing here with a less useful bare timeout message.
            return false;
        }
    }

    /// <summary>
    /// Resolves Punters' Nuxt 3 "_apollo:default" cache's meetings(...) root query into our own
    /// Meeting/RaceEvent shape (grouped Australia/International, matching the two-tier grouping
    /// TroyenRaceIngestor's MeetingFileDto expects — Punters' own query returns a flat list, so
    /// the grouping is inferred here from venue.country.iso2).
    /// </summary>
    private static async Task<string> ReadEmbeddedMeetingsAsync(IPage page)
    {
        const string script = """
            () => {
                function resolveNuxt3(val, cache, seen) {
                    if (val === null || val === undefined) return val;
                    if (Array.isArray(val)) return val.map(v => resolveNuxt3(v, cache, seen));
                    if (typeof val === 'object') {
                        if (val.__ref) {
                            if (seen.has(val.__ref)) return null;
                            const next = cache[val.__ref];
                            return next ? resolveNuxt3(next, cache, new Set(seen).add(val.__ref)) : null;
                        }
                        const out = {};
                        for (const k of Object.keys(val)) out[k] = resolveNuxt3(val[k], cache, seen);
                        return out;
                    }
                    return val;
                }

                // If bot-detection intercepts this navigation (a CAPTCHA/"just a moment"/block
                // page instead of the real site — far more likely from a datacenter/cloud
                // server IP than a residential one), the page simply won't have this Nuxt
                // scaffold at all. Reporting the title/URL/a body snippet here means that shows
                // up directly in the error instead of a bare "cache not found" with no clue why.
                function diagnostics() {
                    return `title="${document.title}" url="${location.href}" bodySnippet="${(document.body.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 200)}"`;
                }

                const el = document.getElementById('__nuxt');
                const app = el && el.__vue_app__;
                const nuxt = app && app.config.globalProperties.$nuxt;
                const cache = nuxt && nuxt.payload && nuxt.payload.data && nuxt.payload.data['_apollo:default'];
                if (!cache) return JSON.stringify({ error: 'No embedded Nuxt3 apollo cache found on this page. ' + diagnostics() });

                const rootQuery = cache['ROOT_QUERY'];
                const mKey = rootQuery && Object.keys(rootQuery).find(k => k.startsWith('meetings('));
                if (!mKey) return JSON.stringify({ error: 'No meetings(...) entry found in the embedded cache. ' + diagnostics() });

                const resolved = resolveNuxt3(rootQuery[mKey], cache, new Set()) || [];

                function buildEvent(meeting, e) {
                    return {
                        id: e.id,
                        meetingId: meeting.id,
                        slug: e.slug,
                        name: e.name,
                        startTime: e.startTime,
                        eventNumber: e.eventNumber,
                        eventClass: e.eventClass || null,
                        status: e.status || null,
                        distance: e.distance != null ? e.distance : null,
                        starters: null,
                        isResulted: !!e.isResulted,
                        isAbandoned: !!e.isAbandoned,
                        // racePrizeMoneyValue + racePrizeMoneyUnit is the race's prize money in
                        // its OWN native currency (e.g. 14756/"GBP" for a UK meeting) — there is
                        // no separate always-AUD field at this meeting-list level, confirmed by
                        // inspecting the raw cache entry directly. ScrapeRaceAsync overwrites this
                        // with the true AUD figure (event.racePrizeMoney) once that race's own
                        // page has been scraped — until then this stays in native currency.
                        racePrizeMoney: e.racePrizeMoneyValue != null ? e.racePrizeMoneyValue : null,
                        racePrizeMoneyUnit: e.racePrizeMoneyUnit || null,
                        trackCondition: e.trackCondition || null,
                        // Punters has no per-event weather query — its meeting-list query only
                        // returns ONE weather object per meeting, so it's copied onto every
                        // event here (a meeting is one place/day, so this is a fair proxy).
                        weather: meeting.weather || null,
                        entryConditions: [],
                        prizeMoney: []
                    };
                }

                function buildMeeting(m) {
                    return {
                        id: m.id,
                        name: m.name,
                        slug: m.slug,
                        meetingDateUtc: m.meetingDateUtc,
                        meetingDateLocal: m.meetingDateLocal,
                        meetingType: m.meetingType || null,
                        meetingCategory: m.meetingCategory || null,
                        meetingStage: m.meetingStage || null,
                        tabStatus: m.tabStatus,
                        state: (m.venue && m.venue.state) || null,
                        trackComments: null,
                        isAbandoned: null,
                        venue: m.venue ? {
                            id: m.venue.id,
                            name: m.venue.name,
                            slug: m.venue.slug,
                            state: m.venue.state,
                            address: m.venue.address,
                            trackMapUrl: m.venue.trackMapUrl || null,
                            straight: m.venue.straight != null ? m.venue.straight : null,
                            straightUnit: m.venue.straightUnit || null,
                            circumference: m.venue.circumference != null ? m.venue.circumference : null,
                            circumferenceUnit: m.venue.circumferenceUnit || null,
                            weatherLastUpdated: m.venue.weatherLastUpdated || null,
                            isClockWise: m.venue.isClockWise != null ? m.venue.isClockWise : null,
                            country: m.venue.country ? {
                                id: m.venue.country.id,
                                name: m.venue.country.name,
                                iso2: m.venue.country.iso2,
                                iso3: m.venue.country.iso3
                            } : null
                        } : null,
                        events: (m['events({})'] || m.events || []).map(e => buildEvent(m, e))
                    };
                }

                const groupsMap = new Map();
                for (const m of resolved) {
                    const iso2 = m.venue && m.venue.country && m.venue.country.iso2;
                    const group = iso2 === 'AU' ? 'Australia' : 'International';
                    if (!groupsMap.has(group)) groupsMap.set(group, []);
                    groupsMap.get(group).push(buildMeeting(m));
                }

                const meetingsGrouped = Array.from(groupsMap.entries()).map(([group, meetings]) => ({ group, meetings }));
                return JSON.stringify({ data: { meetingsGrouped } });
            }
            """;

        return await page.EvaluateAsync<string>(script);
    }

    private static Task<string[]> GetNuxtPayloadDataKeysAsync(IPage page) =>
        page.EvaluateAsync<string[]>("""
            () => {
                const app = document.getElementById('__nuxt') && document.getElementById('__nuxt').__vue_app__;
                const nuxt = app && app.config.globalProperties.$nuxt;
                return Object.keys((nuxt && nuxt.payload && nuxt.payload.data) || {});
            }
            """);

    /// <summary>
    /// Clicking a date tab (Tomorrow/a weekday) does NOT update the Apollo cache that
    /// <see cref="ReadEmbeddedMeetingsAsync"/> reads — confirmed by diffing the cache before and
    /// after a click, it's untouched. Instead it (usually) lands in Nuxt's own useAsyncData
    /// payload under an opaque content-hash key (unrelated to the query variables, so it can't
    /// be predicted or searched for by name) holding an already-resolved (no __ref indirection)
    /// { meetings: [...] } array.
    ///
    /// Finding it by "whichever key is NEW since the click" alone turned out not to be reliable —
    /// Punters can reuse an existing key for a different day's data instead of minting a new one,
    /// which made every non-today scrape fail with "no fresh payload" even though the click
    /// worked fine and the data was sitting right there. So a key is accepted if EITHER it's new
    /// since the click (covers a legitimately empty result set, which has nothing date-bearing to
    /// check), OR its meetings actually carry the requested date (covers a reused key).
    /// </summary>
    private static async Task<string> ReadFreshTabMeetingsAsync(
        IPage page, string[] keysBeforeClick, DateOnly requestedDate, bool filterMeetingsToExactDate = false,
        int timeoutMs = 15_000)
    {
        var keysBeforeClickJs = string.Join(",", keysBeforeClick.Select(k => JsonSerializer.Serialize(k)));
        var requestedDateJs = JsonSerializer.Serialize(requestedDate.ToString("yyyy-MM-dd"));
        var filterMeetingsToExactDateJs = filterMeetingsToExactDate ? "true" : "false";

        string script = $$"""
            () => {
                function diagnostics() {
                    return `title="${document.title}" url="${location.href}" bodySnippet="${(document.body.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 200)}"`;
                }

                const before = new Set([{{keysBeforeClickJs}}]);
                const requestedDate = {{requestedDateJs}};
                const matchesRequestedDate = meetings =>
                    Array.isArray(meetings) && meetings.some(m => typeof m.meetingDateLocal === 'string' && m.meetingDateLocal.startsWith(requestedDate));
                const app = document.getElementById('__nuxt') && document.getElementById('__nuxt').__vue_app__;
                const nuxt = app && app.config.globalProperties.$nuxt;
                const data = (nuxt && nuxt.payload && nuxt.payload.data) || {};
                const freshKeys = Object.keys(data).filter(k => data[k] && Array.isArray(data[k].meetings)
                    && (!before.has(k) || matchesRequestedDate(data[k].meetings)));
                if (freshKeys.length === 0) {
                    const keyCount = Object.keys(data).length;
                    return JSON.stringify({ error: `No fresh meetings payload appeared after clicking the date tab (requested ${requestedDate}, ${keyCount} payload key(s) present). ` + diagnostics() });
                }

                // Punters can split one date tab's data across more than one payload key rather
                // than a single combined one — confirmed live on a Tomorrow-tab click, which held
                // two separate `.meetings` arrays at once, one with New Zealand's meetings and one
                // without. Reading only the first qualifying key (as this used to) could silently
                // drop whichever country group landed in the other key. Merging every qualifying
                // key's meetings, deduped by id (a key already in `before` that merely reuses a
                // date would otherwise resurface the same meeting twice), captures all of them
                // regardless of how many keys Punters happens to have split them across.
                //
                // filterMeetingsToExactDate additionally drops any meeting not actually dated
                // requestedDate — off by default, since a normal same-day tab intentionally mixes
                // in a few meetings whose OWN local calendar date is a day off purely from
                // timezone spread (e.g. UK evening racing still reads as the day before under its
                // own clock) and those legitimately belong in that tab's result. It's turned on
                // only when this tab is being used as a fallback for a day with no tab of its own
                // (see the caller) — there, the tab's payload is mostly a DIFFERENT day's data
                // that merely happens to carry the target day's meetings alongside it, so only the
                // ones actually matching requestedDate should be kept.
                const filterMeetingsToExactDate = {{filterMeetingsToExactDateJs}};
                const seenIds = new Set();
                const resolved = [];
                for (const k of freshKeys) {
                    for (const m of data[k].meetings) {
                        if (!m || m.id == null || seenIds.has(m.id)) continue;
                        if (filterMeetingsToExactDate &&
                            !(typeof m.meetingDateLocal === 'string' && m.meetingDateLocal.startsWith(requestedDate))) continue;
                        seenIds.add(m.id);
                        resolved.push(m);
                    }
                }

                function buildEvent(meeting, e) {
                    return {
                        id: e.id,
                        meetingId: meeting.id,
                        slug: e.slug,
                        name: e.name,
                        startTime: e.startTime,
                        eventNumber: e.eventNumber,
                        eventClass: e.eventClass || null,
                        status: e.status || null,
                        distance: e.distance != null ? e.distance : null,
                        starters: null,
                        isResulted: !!e.isResulted,
                        isAbandoned: !!e.isAbandoned,
                        // racePrizeMoneyValue + racePrizeMoneyUnit is the race's prize money in
                        // its OWN native currency (e.g. 14756/"GBP" for a UK meeting) — see the
                        // matching comment in buildEvent() in ReadEmbeddedMeetingsAsync above for
                        // why, and ScrapeRaceAsync for where this gets overwritten with the true
                        // AUD figure once that race's own page has been scraped.
                        racePrizeMoney: e.racePrizeMoneyValue != null ? e.racePrizeMoneyValue : null,
                        racePrizeMoneyUnit: e.racePrizeMoneyUnit || null,
                        trackCondition: e.trackCondition || null,
                        weather: meeting.weather || null,
                        entryConditions: [],
                        prizeMoney: []
                    };
                }

                function buildMeeting(m) {
                    return {
                        id: m.id,
                        name: m.name,
                        slug: m.slug,
                        meetingDateUtc: m.meetingDateUtc,
                        meetingDateLocal: m.meetingDateLocal,
                        meetingType: m.meetingType || null,
                        meetingCategory: m.meetingCategory || null,
                        meetingStage: m.meetingStage || null,
                        tabStatus: m.tabStatus,
                        state: (m.venue && m.venue.state) || null,
                        trackComments: null,
                        isAbandoned: null,
                        venue: m.venue ? {
                            id: m.venue.id,
                            name: m.venue.name,
                            slug: m.venue.slug,
                            state: m.venue.state,
                            address: m.venue.address,
                            trackMapUrl: m.venue.trackMapUrl || null,
                            straight: m.venue.straight != null ? m.venue.straight : null,
                            straightUnit: m.venue.straightUnit || null,
                            circumference: m.venue.circumference != null ? m.venue.circumference : null,
                            circumferenceUnit: m.venue.circumferenceUnit || null,
                            weatherLastUpdated: m.venue.weatherLastUpdated || null,
                            isClockWise: m.venue.isClockWise != null ? m.venue.isClockWise : null,
                            country: m.venue.country ? {
                                id: m.venue.country.id,
                                name: m.venue.country.name,
                                iso2: m.venue.country.iso2,
                                iso3: m.venue.country.iso3
                            } : null
                        } : null,
                        events: (m['events({})'] || m.events || []).map(e => buildEvent(m, e))
                    };
                }

                const groupsMap = new Map();
                for (const m of resolved) {
                    const iso2 = m.venue && m.venue.country && m.venue.country.iso2;
                    const group = iso2 === 'AU' ? 'Australia' : 'International';
                    if (!groupsMap.has(group)) groupsMap.set(group, []);
                    groupsMap.get(group).push(buildMeeting(m));
                }

                const meetingsGrouped = Array.from(groupsMap.entries()).map(([group, meetings]) => ({ group, meetings }));
                return JSON.stringify({ data: { meetingsGrouped } });
            }
            """;

        try
        {
            await page.WaitForFunctionAsync(
                $$"""
                () => {
                    const before = new Set([{{keysBeforeClickJs}}]);
                    const requestedDate = {{requestedDateJs}};
                    const matchesRequestedDate = meetings =>
                        Array.isArray(meetings) && meetings.some(m => typeof m.meetingDateLocal === 'string' && m.meetingDateLocal.startsWith(requestedDate));
                    const app = document.getElementById('__nuxt') && document.getElementById('__nuxt').__vue_app__;
                    const nuxt = app && app.config.globalProperties.$nuxt;
                    const data = (nuxt && nuxt.payload && nuxt.payload.data) || {};
                    return Object.keys(data).some(k => data[k] && Array.isArray(data[k].meetings)
                        && (!before.has(k) || matchesRequestedDate(data[k].meetings)));
                }
                """,
                new PageWaitForFunctionOptions { Timeout = timeoutMs, PollingInterval = 500 });

            // Punters can land a date tab's data in more than one wave rather than one single
            // response — confirmed live: a fast qualifying key missing New Zealand's meetings
            // entirely, followed shortly after by a fuller one that included them. Reading as
            // soon as the FIRST qualifying key appears (the wait above) risks catching only that
            // initial wave. Poll the total meeting count across every qualifying key a little
            // longer and only proceed once it stops growing (or a hard cap is hit), so a slower
            // second wave has a chance to land too.
            var totalMeetingsScript = $$"""
                () => {
                    const before = new Set([{{keysBeforeClickJs}}]);
                    const requestedDate = {{requestedDateJs}};
                    const matchesRequestedDate = meetings =>
                        Array.isArray(meetings) && meetings.some(m => typeof m.meetingDateLocal === 'string' && m.meetingDateLocal.startsWith(requestedDate));
                    const app = document.getElementById('__nuxt') && document.getElementById('__nuxt').__vue_app__;
                    const nuxt = app && app.config.globalProperties.$nuxt;
                    const data = (nuxt && nuxt.payload && nuxt.payload.data) || {};
                    return Object.keys(data)
                        .filter(k => data[k] && Array.isArray(data[k].meetings) && (!before.has(k) || matchesRequestedDate(data[k].meetings)))
                        .reduce((sum, k) => sum + data[k].meetings.length, 0);
                }
                """;

            var previousTotal = -1;
            var stableReadings = 0;
            var stabilizeDeadline = DateTime.UtcNow.AddMilliseconds(4000);
            while (DateTime.UtcNow < stabilizeDeadline)
            {
                var total = await page.EvaluateAsync<int>(totalMeetingsScript);
                if (total == previousTotal)
                {
                    if (++stableReadings >= 2) break;
                }
                else
                {
                    previousTotal = total;
                    stableReadings = 0;
                }
                await page.WaitForTimeoutAsync(500);
            }
        }
        catch (TimeoutException)
        {
            // Swallowed deliberately, same reasoning as WaitForNuxtAppAsync: the script below
            // still runs and reports a proper diagnostic instead of a bare timeout.
        }

        return await page.EvaluateAsync<string>(script);
    }

    /// <summary>
    /// Reads a race's runners/jockeys/trainers/form/stats out of Punters' Nuxt 3 apollo cache
    /// and normalizes it into our RaceDetail JSON shape, entirely inside the page's JS context.
    /// Only the single most-recent past run is available here (via selection.lastRun) — each
    /// runner's last 5+ starts come from a separate lazy-loaded query, filled in afterwards by
    /// <see cref="ScrapeFullFormsAsync"/> (see ScrapeRaceAsync), which needs each runner's raw
    /// selectionId (carried through in the output below) to line results back up. Stats ship as
    /// raw totalRuns/totalPlaces[]-style counters rather than pre-formatted ratio strings.
    /// </summary>
    private static async Task<string> ExtractRaceDetailAsync(IPage page)
    {
        const string script = """
            () => {
                function resolveNuxt3(val, cache, seen) {
                    if (val === null || val === undefined) return val;
                    if (Array.isArray(val)) return val.map(v => resolveNuxt3(v, cache, seen));
                    if (typeof val === 'object') {
                        if (val.__ref) {
                            if (seen.has(val.__ref)) return null;
                            const next = cache[val.__ref];
                            return next ? resolveNuxt3(next, cache, new Set(seen).add(val.__ref)) : null;
                        }
                        const out = {};
                        for (const k of Object.keys(val)) out[k] = resolveNuxt3(val[k], cache, seen);
                        return out;
                    }
                    return val;
                }

                function diagnostics() {
                    return `title="${document.title}" url="${location.href}" bodySnippet="${(document.body.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 200)}"`;
                }

                const el = document.getElementById('__nuxt');
                const app = el && el.__vue_app__;
                const nuxt = app && app.config.globalProperties.$nuxt;
                const cache = nuxt && nuxt.payload && nuxt.payload.data && nuxt.payload.data['_apollo:default'];
                if (!cache) return JSON.stringify({ error: 'No embedded Nuxt3 apollo cache found on this page. ' + diagnostics() });

                const rootQuery = cache['ROOT_QUERY'];
                if (!rootQuery) return JSON.stringify({ error: 'No ROOT_QUERY in the embedded cache. ' + diagnostics() });

                const eventKey = Object.keys(rootQuery).find(k => k.startsWith('event('));
                const meetingKey = Object.keys(rootQuery).find(k => k.startsWith('meeting('));
                if (!eventKey) return JSON.stringify({ error: 'No event(...) root query found on this page. ' + diagnostics() });

                const event_ = resolveNuxt3(rootQuery[eventKey], cache, new Set());
                const meeting = meetingKey ? resolveNuxt3(rootQuery[meetingKey], cache, new Set()) : null;

                const selKey = Object.keys(event_).find(k => k.startsWith('selections('));
                const selections = selKey ? (event_[selKey] || []) : [];

                function slugify(s) {
                    return (s || '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '');
                }

                // 1 furlong = 201.168m, 1 furlong = 220 yards, matching this scraper's own
                // samples/*-DataDump.json ground truth.
                function metersToDistanceInfo(m) {
                    if (m == null) return { distanceM: null, distanceF: null, distanceMi: null };
                    const furlongs = m / 201.168;
                    let wholeFurlongs = Math.floor(furlongs);
                    let yards = Math.round((furlongs - wholeFurlongs) * 220);
                    if (yards >= 220) { yards -= 220; wholeFurlongs += 1; }
                    return {
                        distanceM: m + 'm',
                        distanceF: furlongs.toFixed(1),
                        distanceMi: wholeFurlongs + 'f ' + yards + 'y'
                    };
                }

                // Punters' own page shows the weight net of jockeyWeightClaim (a negative kg
                // value) when the rider isn't flagged apprentice (e.g. UK conditionals), so
                // sel.weight 75.25 with claim -1.25 renders as 74kg. Flagged apprentices keep
                // the raw weight and the page just adds an "(a-N)" badge beside it. Checked
                // against all 9 runners of a live Bangor-on-Dee card.
                function displayWeightKg(sel) {
                    if (sel.weight == null) return null;
                    const claim = Number(sel.jockeyWeightClaim);
                    const apprentice = sel.jockey && String(sel.jockey.apprentice) === '1';
                    if (apprentice || !claim) return sel.weight;
                    return Math.round((Number(sel.weight) + claim) * 100) / 100;
                }

                function kgToWeightInfo(kg) {
                    if (kg == null) return { weightKg: null, weightImp: null, weightLbs: null };
                    const lbsTotal = Math.round(Number(kg) * 2.20462);
                    const stone = Math.floor(lbsTotal / 14);
                    const remainder = lbsTotal % 14;
                    return {
                        weightKg: String(kg),
                        weightImp: stone + '-' + remainder,
                        weightLbs: String(lbsTotal)
                    };
                }

                function ratio(runs, places) {
                    if (runs === null || runs === undefined) return null;
                    const p = places || [0, 0, 0];
                    return runs + ':' + p.join('-');
                }

                function pct(v) { return v != null ? (v + '%') : null; }
                function money(v) { return v != null ? ('$' + v) : null; }
                function str(v) { return v != null ? String(v) : null; }

                function mapPastRunFromLastRun(lr) {
                    if (!lr) return null;
                    return {
                        type: 'RACE',
                        finishPosition: lr.finishPosition ?? null,
                        starters: lr.eventStarters ?? null,
                        raceNumber: null,
                        course: lr.meetingName ?? null,
                        date: lr.meetingDate ?? null,
                        distance: lr.eventDistance != null ? (lr.eventDistance + 'm') : null,
                        raceName: lr.eventNameForm ?? null,
                        startingPrice: lr.startingWinPriceDecimal != null ? ('$' + lr.startingWinPriceDecimal) : null,
                        jockeyName: null,
                        winnerName: null,
                        secondName: null,
                        thirdName: null,
                        lengthsBehind: lr.margin != null ? (lr.margin + 'L') : null,
                        trackCondition: (lr.trackCondition != null && lr.trackConditionRating != null)
                            ? (lr.trackCondition + ' ' + lr.trackConditionRating) : (lr.trackCondition ?? null),
                        eventClass: null,
                        finishTime: lr.finishTime ?? null,
                        barrierPosition: lr.barrierRow ?? null,
                        runDetail: lr.stewardsReport ?? null,
                        raceResult: { horseName: null, position: lr.finishPosition ?? null }
                    };
                }

                function mapStats(st) {
                    if (!st) return { performanceStatistics: null, rawStats: null };

                    const winRangeStr = Array.isArray(st.winRange) && st.winRange.length
                        ? st.winRange.join('-') + 'm' : null;
                    const placePer = pct(st.placePercentage);
                    const jockeyWinPer = (st.runsByJockey != null && st.runsByJockey > 0 && st.placesByJockey)
                        ? pct(Math.round((st.placesByJockey[0] / st.runsByJockey) * 100)) : null;
                    const synthRuns = st.synthRun ?? st.runsBySynth ?? null;
                    const synthPlaces = st.synthPlaces ?? st.placesBySynth ?? null;

                    return {
                        performanceStatistics: {
                            career: ratio(st.totalRuns, st.totalPlaces),
                            winPer: pct(st.winPercentage),
                            placePer: placePer,
                            showPer: placePer,
                            last10Starts: st.lastTenFigure ?? null,
                            last12Months: ratio(st.lastYearRuns, st.lastYearPlaces),
                            season: ratio(st.currentSeasonRuns, st.currentSeasonPlaces),
                            track: ratio(st.runsByTrack, st.placesByTrack),
                            distance: ratio(st.runsByDistance, st.placesByDistance),
                            trackDistanceCombo: ratio(st.runsByDistTrack, st.placesByDistTrack),
                            wetConditions: ratio(st.wetRuns, st.wetPlaces),
                            prizeMoney: money(st.totalPrizeMoney),
                            avgPrizeMoney: money(st.averagePrizeMoney),
                            winRange: winRangeStr,
                            rating: str(st.rating),
                            jockeyWinPer: jockeyWinPer,
                            jockeyHorse: ratio(st.runsByTrainerJockey, st.placesByTrainerJockey),
                            firstUp: ratio(st.firstUpRuns, st.firstUpPlaces),
                            secondUp: ratio(st.secondUpStarts, st.secondUpPlaces),
                            firm: ratio(st.firmRuns, st.firmPlaces),
                            good: ratio(st.goodRuns, st.goodPlaces),
                            soft: ratio(st.softRuns, st.softPlaces),
                            heavy: ratio(st.heavyRuns, st.heavyPlaces),
                            synthetic: ratio(synthRuns, synthPlaces),
                            clockwise: ratio(st.clockwiseRuns, st.clockwisePlaces),
                            antiClockwise: ratio(st.aClockwiseRuns, st.aClockwisePlaces)
                        },
                        rawStats: {
                            rating: str(st.rating),
                            totalRuns: st.totalRuns ?? null,
                            totalPlaces: st.totalPlaces ?? null,
                            winPercentage: pct(st.winPercentage),
                            placePercentage: pct(st.placePercentage),
                            totalPrizeMoney: money(st.totalPrizeMoney),
                            averagePrizeMoney: money(st.averagePrizeMoney),
                            winRange: winRangeStr,
                            runsByJockey: st.runsByJockey ?? 0,
                            placesByJockey: st.placesByJockey ?? [0, 0, 0],
                            firstUpRuns: st.firstUpRuns ?? null,
                            firstUpPlaces: st.firstUpPlaces ?? null,
                            secondUpStarts: st.secondUpStarts ?? null,
                            thirdUpStarts: st.thirdUpStarts ?? null,
                            lastYearRuns: st.lastYearRuns ?? null,
                            runsByDistance: st.runsByDistance ?? null,
                            runsByTrack: st.runsByTrack ?? null,
                            runsByDistTrack: st.runsByDistTrack ?? null,
                            firmRuns: st.firmRuns ?? null,
                            goodRuns: st.goodRuns ?? null,
                            softRuns: st.softRuns ?? null,
                            runsByTurf: st.runsByTurf ?? null,
                            wetRuns: st.wetRuns ?? null,
                            heavyRuns: st.heavyRuns ?? null,
                            synthRun: synthRuns,
                            clockwiseRuns: st.clockwiseRuns ?? null,
                            currentSeasonRuns: st.currentSeasonRuns ?? null,
                            aClockwiseRuns: st.aClockwiseRuns ?? null,
                            secondUpPlaces: st.secondUpPlaces ?? null,
                            thirdUpPlaces: st.thirdUpPlaces ?? null,
                            lastYearPlaces: st.lastYearPlaces ?? null,
                            placesByDistance: st.placesByDistance ?? null,
                            placesByTrack: st.placesByTrack ?? null,
                            placesByDistTrack: st.placesByDistTrack ?? null,
                            firmPlaces: st.firmPlaces ?? null,
                            goodPlaces: st.goodPlaces ?? null,
                            softPlaces: st.softPlaces ?? null,
                            placesByTurf: st.placesByTurf ?? null,
                            wetPlaces: st.wetPlaces ?? null,
                            heavyPlaces: st.heavyPlaces ?? null,
                            synthPlaces: synthPlaces,
                            currentSeasonPlaces: st.currentSeasonPlaces ?? null,
                            clockwisePlaces: st.clockwisePlaces ?? null,
                            aClockwisePlaces: st.aClockwisePlaces ?? null
                        }
                    };
                }

                const runners = selections.map(sel => {
                    const c = sel.competitor || {};
                    const mapped = mapStats(sel.stats);
                    const pastRuns = sel.lastRun ? [mapPastRunFromLastRun(sel.lastRun)] : [];
                    const lastRunComment = sel.stats && sel.stats.lastRun ? String(sel.stats.lastRun).trim() : null;

                    // Bonus enrichment Punters carries (speed-map prediction, "Punters Edge"
                    // rating, quick-form indicators, price flucs) — stashed under pointers (an
                    // untyped object in the shared Runner DTO)
                    // rather than dropped, since it doesn't fit any existing typed field.
                    const pointers = (sel.quickForm || sel.predictorRatings || sel.prediction || sel.puntersEdge || sel.flucs) ? {
                        quickForm: sel.quickForm || null,
                        predictorRatings: sel.predictorRatings || null,
                        prediction: sel.prediction || null,
                        puntersEdge: sel.puntersEdge || null,
                        flucs: sel.flucs || null
                    } : null;

                    return {
                        runnerId: 'runner-' + (c.slug || slugify(c.name)),
                        // Raw selection id, only used C#-side to correlate this runner with its
                        // getFullFormsBySelectionIds response (see ScrapeFullFormsAsync) — not a
                        // field on the shared Runner DTO, so it's simply ignored on deserialize.
                        selectionId: sel.id != null ? String(sel.id) : null,
                        tabNumber: sel.competitorNumber != null ? String(sel.competitorNumber) : null,
                        runnerName: c.name || null,
                        age: c.age != null ? String(c.age) : null,
                        sex: c.sexShort || null,
                        colour: c.colour || null,
                        sire: c.sire || null,
                        dam: c.dam || null,
                        // Racing-industry country abbreviation shown after a horse's name (e.g.
                        // "(GB)", "(NZ)") to disambiguate horses of the same name. Lives on
                        // competitor.horseCountry (a sibling of competitor.country, which is just
                        // a plain string like "AUS") — that Country object only carries iso2/iso3
                        // here (no nested "horseCountry" subfield; that only exists on the
                        // meeting/venue's own Country, a separately-cached GraphQL selection).
                        horseCountry: (c.horseCountry && (c.horseCountry.iso3 || c.horseCountry.iso2)) || null,
                        draw: sel.barrierNumber || null,
                        barrierPosition: sel.barrierNumber || null,
                        comment: sel.comments || null,
                        silkColourText: sel.racingColours || c.racingColours || null,
                        silkImageUrl: sel.silkImageUrl || (c.imageUrl ? (c.imageUrl.startsWith('//') ? 'https:' + c.imageUrl : c.imageUrl) : null),
                        gearChanges: sel.gearChanges || null,
                        jockey: sel.jockey ? { id: sel.jockey.id, name: sel.jockey.name, slug: sel.jockey.slug } : null,
                        trainer: sel.trainer ? { id: sel.trainer.id, name: sel.trainer.name, slug: sel.trainer.slug } : null,
                        carryingWeight: kgToWeightInfo(displayWeightKg(sel)),
                        lastRun: pastRuns.length ? pastRuns[0].date : null,
                        lastRunComment: lastRunComment,
                        pastRuns: pastRuns,
                        performanceStatistics: mapped.performanceStatistics,
                        rawStats: mapped.rawStats,
                        pointers: pointers,
                        // sel.startingPrice is a past-run-only field (the SP fixes once a race
                        // has actually run) — it's always null here since selections() is the
                        // CURRENT/upcoming race, confirmed by dumping a live selection's raw keys:
                        // there is no "odds"/"fixedOdds"/"currentOdds" field on this type at all.
                        // What Punters' own "Odds" column actually shows is the last entry of
                        // sel.flucs.summary (its price-fluctuation history) — same array the
                        // "Flucs" sparkline column plots, confirmed by cross-checking against
                        // sel.puntersEdge.price, which tracked the same value on a live race.
                        currentOdds: (sel.flucs && Array.isArray(sel.flucs.summary) && sel.flucs.summary.length > 0)
                            ? ('$' + sel.flucs.summary[sel.flucs.summary.length - 1]) : null,
                        isScratched: sel.status === 'SCR' || sel.status === 'Scratched' || sel.status === 'SCRATCHED' || sel.status === 'WDN'
                    };
                });

                const out = {
                    meetingId: (meeting && meeting.id) || event_.meetingId || null,
                    meetingName: meeting && meeting.name ? meeting.name.toUpperCase() : null,
                    country: (meeting && meeting.venue && meeting.venue.country) ? meeting.venue.country.iso3 : null,
                    date: meeting ? meeting.meetingDateLocal : null,
                    raceId: event_.id,
                    slug: event_.slug,
                    raceNumber: event_.eventNumber,
                    raceDistance: metersToDistanceInfo(event_.distance),
                    runners: runners,
                    // event.racePrizeMoney is the AUD total Punters itself computes (the same
                    // figure shown in this race's own "Prize Money" popover) — distinct from
                    // event.racePrizeMoneyValue, which is the native-currency total used at the
                    // meeting-list level. event.prizeMoney[].value is the matching per-place AUD
                    // breakdown (position 1..N). Both are only populated once Punters has
                    // finished processing the race (see class doc comment).
                    racePrizeMoneyAud: event_.racePrizeMoney != null ? event_.racePrizeMoney : null,
                    prizeMoneyBreakdownAud: (event_.prizeMoney || []).map(p => ({
                        position: p.position != null ? String(p.position) : null,
                        value: p.value != null ? p.value : null
                    }))
                };

                return JSON.stringify(out);
            }
            """;

        return await page.EvaluateAsync<string>(script);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cdpBrowser is not null)
        {
            await SaveCloudflareClearanceAsync();
            try { await _cdpBrowser.CloseAsync(); } catch { /* already gone */ }
        }
        else
        {
            if (_context is not null) await _context.CloseAsync();
            if (_browser is not null) await _browser.CloseAsync();
        }

        // The CDP path's browser process wasn't launched by Playwright, so it won't be cleaned
        // up automatically — kill it ourselves.
        try
        {
            if (_browserProcess is { HasExited: false })
            {
                _browserProcess.Kill(entireProcessTree: true);
                _browserProcess.WaitForExit(5_000);
            }
        }
        catch { /* already exited */ }
        _browserProcess?.Dispose();

        // The browser can take a moment to release its profile files after exiting.
        if (_profileDir is not null)
        {
            for (var i = 0; i < 5 && Directory.Exists(_profileDir); i++)
            {
                TryDeleteDirectory(_profileDir);
                if (Directory.Exists(_profileDir)) await Task.Delay(500);
            }
        }

        _playwright?.Dispose();
    }
}
