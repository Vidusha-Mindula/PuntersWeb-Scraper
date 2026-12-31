namespace PuntersScraper.Shared.Scraping;

public sealed class ScraperOptions
{
    /// <summary>
    /// Which browser engine to drive. Defaults to Chrome (Playwright's bundled Chromium) — the
    /// only one this scraper's bot-detection workarounds have actually been tested against. See
    /// <see cref="ScraperBrowserChoice"/> for the tradeoffs of Firefox/Edge.
    /// </summary>
    public ScraperBrowserChoice Browser { get; set; } = ScraperBrowserChoice.Chrome;

    /// <summary>
    /// Run Chromium headless. Defaults to false: headless Chromium was observed getting
    /// hard-blocked (HTTP 403) on the very first page load by bot-detection, while a headed
    /// (visible) browser passed every time in testing. Try true first if you'd rather not see
    /// the browser window — if you start seeing HTTP 403s, switch back to false.
    /// </summary>
    public bool Headless { get; set; } = false;

    /// <summary>
    /// When Headless is false, position the browser window off-screen so it renders as a real
    /// (non-headless) browser — which is what gets past bot-detection reliably — but never
    /// actually appears on screen or steals focus. This is the recommended way to run
    /// "invisibly": true headless mode gets blocked, but you also don't want a visible window
    /// popping up. Has no effect when Headless is true. Defaults to true. The one exception: if
    /// Cloudflare needs a person to tick its checkbox, the window is shown until that's done.
    /// </summary>
    public bool HideWindow { get; set; } = true;

    /// <summary>
    /// Called when the browser window has been shown because Cloudflare needs a person to tick
    /// its checkbox, so the app can alert the user. May be called from any thread.
    /// </summary>
    public Action? OnManualVerificationNeeded { get; set; }

    /// <summary>
    /// Page navigation timeout in milliseconds.
    /// </summary>
    public int NavigationTimeoutMs { get; set; } = 45_000;

    /// <summary>
    /// How long to let the page settle after load before issuing our own query, so the
    /// request looks like it follows a normal page visit rather than firing instantly.
    /// </summary>
    public int SettleDelayMs { get; set; } = 1500;
}
