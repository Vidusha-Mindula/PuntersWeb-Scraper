using System.Collections.ObjectModel;
using System.IO;
using System.Media;
using System.Text.Json;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PuntersScraper.App.Services;
using PuntersScraper.Core.Scraping;
using PuntersScraper.Shared.Json;
using PuntersScraper.Shared.Messaging;
using PuntersScraper.Shared.Models;
using PuntersScraper.Shared.Scraping;

namespace PuntersScraper.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly Dictionary<(DateOnly Date, Discipline Discipline), ScrapeResult> _lastResults = new();

    /// <summary>Race detail keyed by raceId.</summary>
    private readonly Dictionary<string, RaceDetail> _raceDetails = new();

    private readonly AppSettings _settings = AppSettings.Load();

    /// <summary>Publishes one "meeting.scraped" event per finished meeting (see the publish hook in
    /// <see cref="ScrapeDatesAsync"/>). One long-lived instance, next to <see cref="_settings"/>,
    /// disposed on app exit via <see cref="DisposeEventPublisherAsync"/> from App.OnExit.</summary>
    private readonly RabbitMqMeetingEventPublisher _eventPublisher;

    private bool _loadingSettings;

    private UpdateInfo? _pendingUpdate;
    private CancellationTokenSource? _cts;
    private string? _pendingNoticeId;

    /// <summary>The exact request (disciplines/dates/filters) behind the run currently sitting in
    /// <see cref="Meetings"/> — remembered so <see cref="ContinueAsync"/> can re-enter
    /// <see cref="ScrapeDatesAsync"/> with the same parameters after a Stop, rather than needing
    /// the user to re-select everything.</summary>
    private ScrapeRequest? _lastScrapeRequest;

    /// <summary>True only right after a run ends via Stop (not a clean finish or a hard failure) —
    /// gates <see cref="ContinueCommand"/> so it's only ever offered when there's actually
    /// unfinished work left over from <see cref="_lastScrapeRequest"/>.</summary>
    private bool _canResume;

    /// <summary>One discipline/date combo plus which country group it's scoped to — a single
    /// <see cref="ScrapeDatesAsync"/> call takes a list of these so e.g. Australia and
    /// International (each with their own day(s)/discipline(s)) can be listed and scraped
    /// together, in one browser session, instead of needing separate calls.</summary>
    private sealed record ScrapeSubRequest(List<Discipline> Disciplines, List<DateOnly> Dates, string GroupFilter);

    private sealed record ScrapeRequest(
        List<ScrapeSubRequest> SubRequests, string CountryFilter, string CourseFilter);

    /// <summary>Ticks on the UI thread (via WPF's Dispatcher) so its handler can safely touch
    /// <see cref="Meetings"/> and other bound properties directly, the same as a button click —
    /// a background <see cref="System.Threading.Timer"/> would require manual Dispatcher.Invoke
    /// marshaling to avoid a cross-thread collection exception.</summary>
    private readonly DispatcherTimer _autoScrapeTimer;

    /// <summary>"{yyyy-MM-dd}T{HH:mm}" of every slot that's already fired today — guards against
    /// firing the same slot twice if a tick happens to land on its time more than once (a slot's
    /// Australia and International runs both count as part of that one firing). Pruned back to
    /// just today's entries on each tick rather than ever being cleared outright, so it doesn't
    /// grow unbounded across a long-running session.</summary>
    private readonly HashSet<string> _firedAutoScrapeSlotKeys = new();

    public MainViewModel()
    {
        _eventPublisher = new RabbitMqMeetingEventPublisher(_settings);

        _loadingSettings = true;
        DownloadFolder = _settings.DownloadFolder;
        AutoExportAfterScrape = _settings.AutoExportAfterScrape;
        UseDevEnvironment = _settings.TargetEnvironment == TargetEnvironment.Dev;
        UseCustomEnvironment = _settings.TargetEnvironment == TargetEnvironment.Custom;
        UseProdEnvironment = !UseDevEnvironment && !UseCustomEnvironment;
        CustomBucketName = _settings.CustomS3BucketName;
        AutoScrapeEnabled = _settings.AutoScrapeEnabled;
        foreach (var slot in _settings.AutoScrapeSlots)
        {
            var row = AutoScrapeSlotRow.From(slot);
            row.Changed += SaveAutoScrapeSlots;
            AutoScrapeSlots.Add(row);
        }
        AutoScrapeLastRunSummary = _settings.AutoScrapeLastRunSummary;
        UseFirefoxBrowser = _settings.ScraperBrowser == nameof(ScraperBrowserChoice.Firefox);
        UseEdgeBrowser = _settings.ScraperBrowser == nameof(ScraperBrowserChoice.Edge);
        UseChromeBrowser = !UseFirefoxBrowser && !UseEdgeBrowser;
        RaceUploadToS3 = _settings.RaceByRaceUploadToS3;
        _loadingSettings = false;

        foreach (var option in CountryOptions) option.SelectionChanged += RecomputeCountryCodeFilter;

        _ = CheckForUpdatesAsync();
        _ = CheckForDeveloperNoticeAsync();        _autoScrapeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _autoScrapeTimer.Tick += (_, _) => _ = AutoScrapeTickAsync();
        _autoScrapeTimer.Start();
    }

    [ObservableProperty]
    private DateTime selectedDate = DateTime.Today;

    [ObservableProperty]
    private bool scrapeHorses = true;

    [ObservableProperty]
    private bool scrapeGreyhounds = true;

    [ObservableProperty]
    private bool scrapeHarness = true;

    [ObservableProperty]
    private bool headless;

    // --- Browser choice (see the Browser tab). Backed by three mutually-exclusive RadioButtons
    // (same GroupName in XAML) rather than one enum-valued property, since that's a plain bool
    // binding with no converter needed, matching every other checkbox/toggle in this app. ---
    [ObservableProperty]
    private bool useChromeBrowser = true;

    [ObservableProperty]
    private bool useFirefoxBrowser;

    [ObservableProperty]
    private bool useEdgeBrowser;

    private ScraperBrowserChoice SelectedScraperBrowser =>
        UseFirefoxBrowser ? ScraperBrowserChoice.Firefox :
        UseEdgeBrowser ? ScraperBrowserChoice.Edge :
        ScraperBrowserChoice.Chrome;

    // Checked once at startup (installed/uninstalled doesn't change while the app is running) and
    // bound to each RadioButton's IsEnabled on the Browser tab, so picking an unusable option
    // isn't even possible rather than failing later when a scrape actually starts.
    public bool IsChromeInstalled { get; } = ScraperBrowserAvailability.IsInstalled(ScraperBrowserChoice.Chrome);
    public bool IsFirefoxInstalled { get; } = ScraperBrowserAvailability.IsInstalled(ScraperBrowserChoice.Firefox);
    public bool IsEdgeInstalled { get; } = ScraperBrowserAvailability.IsInstalled(ScraperBrowserChoice.Edge);

    /// <summary>Comma-separated ISO2 codes of every checked <see cref="CountryOptions"/> row plus
    /// every code typed into <see cref="ManualCountryCodes"/> (e.g. "AU,NZ,US"), recomputed by
    /// <see cref="RecomputeCountryCodeFilter"/> whenever either changes. Blank = no filter. This is
    /// what's actually passed to <see cref="ScrapeDatesAsync"/> — the checklist and text box are
    /// just its UI.</summary>
    [ObservableProperty]
    private string countryCodeFilter = "";

    /// <summary>Free-text ISO2 codes (comma/space-separated, e.g. "IN, SE") for countries not on
    /// the curated <see cref="CountryOptions"/> list — merged into <see cref="CountryCodeFilter"/>
    /// alongside whatever's checked, rather than replacing it.</summary>
    [ObservableProperty]
    private string manualCountryCodes = "";

    partial void OnManualCountryCodesChanged(string value) => RecomputeCountryCodeFilter();

    /// <summary>Curated checklist backing the manual Scraper tab's country picker. Deliberately a
    /// fixed common-racing-countries list rather than derived from live scrape results — there's
    /// no way to know what countries exist for a date without already having scraped it, which is
    /// the very thing this filter exists to narrow down before doing. Extend this list by hand if
    /// Punters starts covering somewhere not on it.</summary>
    public ObservableCollection<CountryOption> CountryOptions { get; } = new()
    {
        new CountryOption { Iso2 = "AU", Name = "Australia" },
        new CountryOption { Iso2 = "NZ", Name = "New Zealand" },
        new CountryOption { Iso2 = "GB", Name = "United Kingdom" },
        new CountryOption { Iso2 = "IE", Name = "Ireland" },
        new CountryOption { Iso2 = "FR", Name = "France" },
        new CountryOption { Iso2 = "US", Name = "United States" },
        new CountryOption { Iso2 = "HK", Name = "Hong Kong" },
        new CountryOption { Iso2 = "SG", Name = "Singapore" },
        new CountryOption { Iso2 = "JP", Name = "Japan" },
        new CountryOption { Iso2 = "ZA", Name = "South Africa" },
        new CountryOption { Iso2 = "AE", Name = "UAE" },
        new CountryOption { Iso2 = "MO", Name = "Macau" },
        new CountryOption { Iso2 = "DE", Name = "Germany" },
        new CountryOption { Iso2 = "CA", Name = "Canada" },
        new CountryOption { Iso2 = "TR", Name = "Turkey" },
        new CountryOption { Iso2 = "ES", Name = "Spain" },
        new CountryOption { Iso2 = "MX", Name = "Mexico" },
        new CountryOption { Iso2 = "PA", Name = "Panama" },
    };

    /// <summary>Shown on the picker button — e.g. "All countries", "Australia", or "3 countries"
    /// once more than two codes are active (comma-joining every name gets unreadable past that).
    /// See <see cref="SelectedCountriesDetail"/> for the untruncated version shown below it.</summary>
    public string CountryFilterSummary
    {
        get
        {
            var codes = ParseCountryCodes(CountryCodeFilter);
            if (codes.Length == 0) return "All countries";
            return codes.Length > 2 ? $"{codes.Length} countries" : string.Join(", ", CountryLabels(codes));
        }
    }

    /// <summary>Every active country's full name (or raw code, if it's a manually-typed one not on
    /// the curated list), comma-joined with nothing left out — unlike <see cref="CountryFilterSummary"/>,
    /// which truncates past two so the picker button itself stays a fixed width. Bound below the
    /// picker so the exact selection stays visible without reopening the popup. Empty when nothing
    /// is selected (all countries).</summary>
    public string SelectedCountriesDetail => string.Join(", ", CountryLabels(ParseCountryCodes(CountryCodeFilter)));

    public bool HasCountriesSelected => CountryCodeFilter.Length > 0;

    private IEnumerable<string> CountryLabels(IEnumerable<string> codes) => codes.Select(code =>
        CountryOptions.FirstOrDefault(c => string.Equals(c.Iso2, code, StringComparison.OrdinalIgnoreCase))?.Name
        ?? code.ToUpperInvariant());

    [RelayCommand]
    private void ClearCountrySelection()
    {
        foreach (var option in CountryOptions) option.IsSelected = false;
        ManualCountryCodes = "";
    }

    private void RecomputeCountryCodeFilter()
    {
        var checkedCodes = CountryOptions.Where(c => c.IsSelected).Select(c => c.Iso2);
        var manualCodes = ParseCountryCodes(ManualCountryCodes).Select(c => c.ToUpperInvariant());
        CountryCodeFilter = string.Join(",", checkedCodes.Concat(manualCodes).Distinct(StringComparer.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(CountryFilterSummary));
        OnPropertyChanged(nameof(SelectedCountriesDetail));
        OnPropertyChanged(nameof(HasCountriesSelected));
    }

    /// <summary>Optional filter: only scrape meetings whose course/meeting name contains this text (case-insensitive). Blank = no filter.</summary>
    [ObservableProperty]
    private string courseNameFilter = "";

    [ObservableProperty]
    private bool isBusy;

    /// <summary>True while a cancellation has been requested but the scrape hasn't unwound yet —
    /// disables the Stop button so a second click can't fire mid-teardown.</summary>
    [ObservableProperty]
    private bool isStopping;

    [ObservableProperty]
    private string statusText = "Ready.";

    /// <summary>Default folder that Export JSON opens to, and that auto-export writes to
    /// directly (no dialog). Remembered across app restarts.</summary>
    [ObservableProperty]
    private string downloadFolder = "";

    /// <summary>When set, a successful scrape immediately exports to <see cref="DownloadFolder"/>
    /// with no folder-picker prompt.</summary>
    [ObservableProperty]
    private bool autoExportAfterScrape;

    // --- Prod/Dev/Custom environment toggle (Scraper tab). Picks where every scrape is delivered:
    // the S3 bucket (Prod "queue" / Dev "got" / Custom: typed in) and the RabbitMQ broker (none for
    // Custom) — see AppSettings.TargetEnvironment. Mutually-exclusive RadioButtons, same plain-bool
    // pattern as the browser choice above. Every scraped meeting is always uploaded to the
    // selected environment's bucket. ---
    [ObservableProperty]
    private bool useProdEnvironment = true;

    [ObservableProperty]
    private bool useDevEnvironment;

    [ObservableProperty]
    private bool useCustomEnvironment;

    /// <summary>Bucket typed in for the Custom environment; the input is only shown while Custom
    /// is selected.</summary>
    [ObservableProperty]
    private string customBucketName = "";

    /// <summary>The toggle is locked while a scrape runs, so a single run can never deliver some
    /// meetings to Dev and others to Prod.</summary>
    public bool CanSwitchEnvironment => !IsBusy;

    /// <summary>When set, <see cref="AutoScrapeTickAsync"/> fires a scrape automatically at each
    /// slot in <see cref="AutoScrapeSlots"/> whose time matches, for as long as this app stays
    /// open — there is no scheduling once the app is closed.</summary>
    [ObservableProperty]
    private bool autoScrapeEnabled;

    /// <summary>Every scheduled time, editable on the Auto Scraper tab — each with its own
    /// independent Australia and International day(s)/discipline(s) selection (either or both can
    /// be disabled). Each row persists itself (via <see cref="SaveAutoScrapeSlots"/>) whenever its
    /// time or either country's settings change, same pattern as <see cref="CountryOptions"/>.</summary>
    public ObservableCollection<AutoScrapeSlotRow> AutoScrapeSlots { get; } = new();

    [RelayCommand]
    private void AddAutoScrapeSlot()
    {
        var row = new AutoScrapeSlotRow();
        row.Changed += SaveAutoScrapeSlots;
        AutoScrapeSlots.Add(row);
        SaveAutoScrapeSlots();
    }

    [RelayCommand]
    private void RemoveAutoScrapeSlot(AutoScrapeSlotRow? row)
    {
        if (row is null) return;
        AutoScrapeSlots.Remove(row);
        SaveAutoScrapeSlots();
    }

    private void SaveAutoScrapeSlots()
    {
        _settings.AutoScrapeSlots = AutoScrapeSlots.Select(r => r.ToSlot()).ToList();
        _settings.Save();
    }

    [ObservableProperty]
    private string autoScrapeLastRunSummary = "";

    /// <summary>True once a newer release than the one currently running has been found on
    /// GitHub — drives the update banner's visibility in MainWindow.</summary>
    [ObservableProperty]
    private bool updateAvailable;

    [ObservableProperty]
    private string updateStatusText = "";

    [ObservableProperty]
    private string updateButtonText = "Update Now";

    [ObservableProperty]
    private bool isUpdating;

    /// <summary>0-100 while the installer downloads. Only meaningful when
    /// <see cref="IsUpdateDownloadIndeterminate"/> is false — see UpdateChecker.DownloadInstallerAsync.</summary>
    [ObservableProperty]
    private double updateDownloadPercent;

    /// <summary>True if the download has no known total size to compute a percentage against
    /// (GitHub didn't send a Content-Length) — shows a spinning bar instead of a stalled 0%, so
    /// it's still clear the download is progressing rather than stuck.</summary>
    [ObservableProperty]
    private bool isUpdateDownloadIndeterminate;

    // --- "Switch version" (see the Browser tab) — installs any past release on demand, not just
    // whatever CheckAsync surfaces automatically, so this is also how a downgrade is done: pick
    // an older version from the list and click Install, same silent install/relaunch flow as the
    // update banner's "Update Now". ---

    public ObservableCollection<ReleaseInfo> AvailableReleases { get; } = new();

    [ObservableProperty]
    private ReleaseInfo? selectedRelease;

    [ObservableProperty]
    private bool isLoadingReleases;

    [ObservableProperty]
    private bool isInstallingVersion;

    [ObservableProperty]
    private string versionPickerStatus = "";

    partial void OnSelectedReleaseChanged(ReleaseInfo? value) => InstallSelectedVersionCommand.NotifyCanExecuteChanged();

    partial void OnIsLoadingReleasesChanged(bool value) => LoadReleasesCommand.NotifyCanExecuteChanged();

    partial void OnIsInstallingVersionChanged(bool value)
    {
        LoadReleasesCommand.NotifyCanExecuteChanged();
        InstallSelectedVersionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Populates <see cref="AvailableReleases"/> from GitHub — not done automatically at
    /// startup (unlike the newer-version banner's own background check) since this is an
    /// on-demand "show me the options" action, not something worth an API call every launch.</summary>
    [RelayCommand(CanExecute = nameof(CanLoadReleases))]
    private async Task LoadReleasesAsync()
    {
        IsLoadingReleases = true;
        VersionPickerStatus = "Checking available versions...";

        var releases = await UpdateChecker.ListReleasesAsync();
        AvailableReleases.Clear();
        foreach (var release in releases) AvailableReleases.Add(release);

        SelectedRelease = AvailableReleases.FirstOrDefault(r => r.DisplayText != $"v{AppVersion}") ?? AvailableReleases.FirstOrDefault();
        VersionPickerStatus = AvailableReleases.Count == 0
            ? "Couldn't load releases from GitHub — check your connection, or the repo isn't configured yet."
            : $"{AvailableReleases.Count} version(s) available. Currently running v{AppVersion}.";

        IsLoadingReleases = false;
    }

    private bool CanLoadReleases() => !IsLoadingReleases && !IsInstallingVersion;

    /// <summary>Downloads and silently installs <see cref="SelectedRelease"/> — identical flow to
    /// <see cref="UpdateNowAsync"/>, just against whichever release the user picked instead of
    /// always the newest. Inno Setup's own [Files] entries use "ignoreversion" (see
    /// installer/PuntersScraper.iss), so installing an older build over a newer one really does
    /// downgrade the files on disk rather than being silently skipped.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallSelectedVersion))]
    private async Task InstallSelectedVersionAsync()
    {
        if (SelectedRelease is not { } release) return;

        try
        {
            IsInstallingVersion = true;
            VersionPickerStatus = $"Downloading {release.DisplayText}... 0%";

            IProgress<double> downloadProgress = new Progress<double>(pct =>
            {
                VersionPickerStatus = pct < 0
                    ? $"Downloading {release.DisplayText}..."
                    : $"Downloading {release.DisplayText}... {pct:0}%";
            });

            var installerPath = await UpdateChecker.DownloadInstallerAsync(release.DownloadUrl, downloadProgress);

            VersionPickerStatus = "Launching installer...";
            UpdateChecker.LaunchInstaller(installerPath);

            // Same reasoning as UpdateNowAsync: the installer needs this process's files
            // unlocked, so closing right after launching it is what makes that possible.
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            VersionPickerStatus = $"Install failed: {ex.Message}";
            LogError("App update", "", ex);
            IsInstallingVersion = false;
        }
    }

    private bool CanInstallSelectedVersion() => SelectedRelease is not null && !IsInstallingVersion;

    /// <summary>True once a developer notice (see DeveloperNoticeChecker) the user hasn't already
    /// dismissed has been found — drives the "Developer Note" banner's visibility.</summary>
    [ObservableProperty]
    private bool developerNoticeVisible;

    [ObservableProperty]
    private string developerNoticeTitle = "";

    [ObservableProperty]
    private string developerNoticeMessage = "";

    public ObservableCollection<MeetingRow> Meetings { get; } = new();

    /// <summary>Read once from the running build's own assembly metadata (see UpdateChecker,
    /// which already reads this to compare against GitHub releases) — the single source both the
    /// title bar and header subtitle display from, so they can never show a different version than
    /// what the update check itself is comparing against.</summary>
    public string AppVersion => UpdateChecker.CurrentVersionText;

    public string WindowTitle => $"Punters Meetings Scraper v{AppVersion}  ·  by VM";

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSwitchEnvironment));
        ScrapeCommand.NotifyCanExecuteChanged();
        ExportJsonCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        ClearResultsCommand.NotifyCanExecuteChanged();
        ContinueCommand.NotifyCanExecuteChanged();
        SearchRaceMeetingsCommand.NotifyCanExecuteChanged();
        StartRaceDownloadCommand.NotifyCanExecuteChanged();
        ClearBrowserDataCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Moves a meeting higher in <see cref="Meetings"/> — since the race-scrape loop in
    /// <see cref="ScrapeDatesAsync"/> always picks whichever unfinished meeting currently sits
    /// highest in this same list, reordering it here (before or even while a scrape is running)
    /// directly changes what gets scraped next.</summary>
    [RelayCommand]
    private void MoveMeetingUp(MeetingRow? row)
    {
        if (row is null) return;
        var index = Meetings.IndexOf(row);
        if (index <= 0) return;
        Meetings.Move(index, index - 1);
    }

    [RelayCommand]
    private void MoveMeetingDown(MeetingRow? row)
    {
        if (row is null) return;
        var index = Meetings.IndexOf(row);
        if (index < 0 || index >= Meetings.Count - 1) return;
        Meetings.Move(index, index + 1);
    }

    /// <summary>Resumes the scrape stopped via <see cref="Stop"/> — re-enters
    /// <see cref="ScrapeDatesAsync"/> with the same request, which skips every date/discipline
    /// combo already fetched and every race already recorded, so only what didn't finish gets
    /// (re)done.</summary>
    [RelayCommand(CanExecute = nameof(CanContinue))]
    private async Task ContinueAsync()
    {
        if (_lastScrapeRequest is not { } request) return;
        await ScrapeDatesAsync(
            request.SubRequests, request.CountryFilter, request.CourseFilter, isResume: true);
    }

    private bool CanContinue() => !IsBusy && _canResume && _lastScrapeRequest is not null;

    partial void OnIsStoppingChanged(bool value) => StopCommand.NotifyCanExecuteChanged();

    /// <summary>Cancels the running scrape. Takes effect at the next checkpoint the scraper
    /// checks — typically within a few seconds, once the in-flight page navigation/settle
    /// finishes — rather than instantly, since Playwright's own calls don't observe the token
    /// directly.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (!IsBusy || _cts is null) return;
        IsStopping = true;
        StatusText = "Stopping — finishing the current request...";
        _cts.Cancel();
    }

    private bool CanStop() => IsBusy && !IsStopping;

    /// <summary>Clears the results grid/status (from either a finished, stopped, or failed run) —
    /// shared by both the Scraper and Auto Scraper tabs since they show the same
    /// <see cref="Meetings"/> collection. Disabled while a scrape is running so it can't be used
    /// to wipe an in-progress run's rows out from under it.</summary>
    [RelayCommand(CanExecute = nameof(CanClearResults))]
    private void ClearResults()
    {
        Meetings.Clear();
        _lastResults.Clear();
        _raceDetails.Clear();
        _lastScrapeRequest = null;
        _canResume = false;
        ContinueCommand.NotifyCanExecuteChanged();
        StatusText = "Ready.";
    }

    private bool CanClearResults() => !IsBusy;

    partial void OnDownloadFolderChanged(string value)
    {
        if (_loadingSettings) return;
        _settings.DownloadFolder = value;
        _settings.Save();
    }

    partial void OnAutoExportAfterScrapeChanged(bool value)
    {
        if (_loadingSettings) return;
        _settings.AutoExportAfterScrape = value;
        _settings.Save();
    }

    partial void OnUseProdEnvironmentChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.TargetEnvironment = TargetEnvironment.Prod;
        _settings.Save();
        OnPropertyChanged(nameof(S3TargetSummary));
    }

    partial void OnUseDevEnvironmentChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.TargetEnvironment = TargetEnvironment.Dev;
        _settings.Save();
        OnPropertyChanged(nameof(S3TargetSummary));
    }

    partial void OnUseCustomEnvironmentChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.TargetEnvironment = TargetEnvironment.Custom;
        _settings.Save();
        OnPropertyChanged(nameof(S3TargetSummary));
    }

    partial void OnCustomBucketNameChanged(string value)
    {
        if (_loadingSettings) return;
        _settings.CustomS3BucketName = value;
        _settings.Save();
        OnPropertyChanged(nameof(S3TargetSummary));
    }

    /// <summary>Closes the RabbitMQ connection on shutdown — called from App.OnExit. Bounded by a
    /// short timeout inside the publisher so exit never hangs on an unreachable broker.</summary>
    public ValueTask DisposeEventPublisherAsync() => _eventPublisher.DisposeAsync();

    // Only persist on the transition to true — RadioButtons sharing a GroupName also fire the
    // sibling's changed handler with false at the same time (as the framework unchecks it), and
    // reacting to that false transition too would just mean whichever handler happens to run
    // last decides the saved value instead of the one the user actually clicked.
    partial void OnUseChromeBrowserChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.ScraperBrowser = nameof(ScraperBrowserChoice.Chrome);
        _settings.Save();
    }

    partial void OnUseFirefoxBrowserChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.ScraperBrowser = nameof(ScraperBrowserChoice.Firefox);
        _settings.Save();
    }

    partial void OnUseEdgeBrowserChanged(bool value)
    {
        if (_loadingSettings || !value) return;
        _settings.ScraperBrowser = nameof(ScraperBrowserChoice.Edge);
        _settings.Save();
    }

    partial void OnAutoScrapeEnabledChanged(bool value)
    {
        if (_loadingSettings) return;
        _settings.AutoScrapeEnabled = value;
        _settings.Save();
    }

    /// <summary>Ticks every 30s on the UI thread. Every <see cref="AutoScrapeSlots"/> entry whose
    /// time matches now, times its enabled country run(s) (Australia and/or International) into
    /// one combined <see cref="ScrapeDatesAsync"/> call — a single browser session that lists
    /// every one of them up front and only then scrapes full race detail for the combined set, so
    /// e.g. Australia's and International's meetings both end up in the grid together rather than
    /// International only appearing once Australia is already fully done.</summary>
    private async Task AutoScrapeTickAsync()
    {
        if (!AutoScrapeEnabled || IsBusy) return;

        var now = DateTime.Now;
        var todayPrefix = now.ToString("yyyy-MM-dd");
        _firedAutoScrapeSlotKeys.RemoveWhere(k => !k.StartsWith(todayPrefix, StringComparison.Ordinal));

        var currentTime = now.ToString("HH:mm");
        var dueSlots = AutoScrapeSlots
            .Where(s => s.Time == currentTime)
            .Where(s => _firedAutoScrapeSlotKeys.Add($"{todayPrefix}T{s.Time}"))
            .ToList();
        if (dueSlots.Count == 0) return;

        var today = DateOnly.FromDateTime(now);
        var requests = new List<ScrapeSubRequest>();
        var firedLabels = new List<string>();

        foreach (var slot in dueSlots)
        foreach (var (groupName, run) in new[] { ("Australia", slot.Australia), ("International", slot.International) })
        {
            if (!run.Enabled) continue;

            var disciplines = new List<Discipline>();
            if (run.Horses) disciplines.Add(Discipline.Horses);
            if (run.Greyhounds) disciplines.Add(Discipline.Greyhounds);
            if (run.Harness) disciplines.Add(Discipline.Harness);
            if (disciplines.Count == 0) continue;

            var dates = new List<DateOnly>();
            if (run.IncludeToday) dates.Add(today);
            if (run.IncludeTomorrow) dates.Add(today.AddDays(1));
            if (run.IncludeDayAfterTomorrow) dates.Add(today.AddDays(2));
            if (dates.Count == 0) continue;

            requests.Add(new ScrapeSubRequest(disciplines, dates, groupName));
            firedLabels.Add($"{slot.Time} {groupName}");
        }

        if (requests.Count == 0) return;

        await ScrapeDatesAsync(requests, countryFilter: "", courseFilter: "");

        AutoScrapeLastRunSummary = $"[{string.Join(", ", firedLabels)}] {StatusText}";
        _settings.AutoScrapeLastRunUtc = DateTime.UtcNow;
        _settings.AutoScrapeLastRunSummary = AutoScrapeLastRunSummary;
        _settings.Save();
    }

    private async Task CheckForUpdatesAsync()
    {
        var update = await UpdateChecker.CheckAsync();
        if (update is null) return;

        _pendingUpdate = update;
        UpdateStatusText = $"Update available: v{update.Version}";
        UpdateAvailable = true;
    }

    private async Task CheckForDeveloperNoticeAsync()
    {
        var notice = await DeveloperNoticeChecker.CheckAsync();
        if (notice is null) return;
        if (notice.Id == _settings.LastSeenNoticeId) return;

        _pendingNoticeId = notice.Id;
        DeveloperNoticeTitle = notice.Title;
        DeveloperNoticeMessage = notice.Message;
        DeveloperNoticeVisible = true;
    }

    /// <summary>The only way this banner closes — a deliberate "I've read this" action rather
    /// than an easy-to-misclick X, so dismissing it actually means the user saw the message.</summary>
    [RelayCommand]
    private void DismissDeveloperNotice()
    {
        if (_pendingNoticeId is null) return;

        _settings.LastSeenNoticeId = _pendingNoticeId;
        _settings.Save();
        DeveloperNoticeVisible = false;
    }

    [RelayCommand(CanExecute = nameof(CanUpdateNow))]
    private async Task UpdateNowAsync()
    {
        if (_pendingUpdate is null) return;

        try
        {
            IsUpdating = true;
            UpdateDownloadPercent = 0;
            IsUpdateDownloadIndeterminate = false;
            UpdateButtonText = "Downloading... 0%";

            IProgress<double> downloadProgress = new Progress<double>(pct =>
            {
                if (pct < 0)
                {
                    IsUpdateDownloadIndeterminate = true;
                    UpdateButtonText = "Downloading...";
                    return;
                }

                UpdateDownloadPercent = pct;
                UpdateButtonText = $"Downloading... {pct:0}%";
            });

            var installerPath = await UpdateChecker.DownloadInstallerAsync(_pendingUpdate.DownloadUrl, downloadProgress);

            UpdateButtonText = "Launching installer...";
            UpdateChecker.LaunchInstaller(installerPath);

            // The installer needs this process's files unlocked to overwrite them — closing
            // right after launching it (rather than waiting for it to finish) is what makes that
            // possible, same as a user manually closing the app before running Setup.exe by hand.
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusText = $"Update failed: {ex.Message}";
            LogError("App update", "", ex);
            IsUpdating = false;
            IsUpdateDownloadIndeterminate = false;
            UpdateDownloadPercent = 0;
            UpdateButtonText = "Update Now";
        }
    }

    private bool CanUpdateNow() => UpdateAvailable && !IsUpdating;

    partial void OnUpdateAvailableChanged(bool value) => UpdateNowCommand.NotifyCanExecuteChanged();

    partial void OnIsUpdatingChanged(bool value) => UpdateNowCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void BrowseDownloadFolder()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose the default folder to save scraped JSON files to",
            SelectedPath = DownloadFolder,
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            DownloadFolder = dialog.SelectedPath;
        }
    }

    /// <summary>
    /// Scrapes meetings for every selected discipline on the selected date, and always follows up
    /// by scraping full runner/jockey/form detail for every race in every matching meeting — there
    /// is no separate "meetings only" mode; one Scrape click always gets everything.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanScrape))]
    private async Task ScrapeAsync()
    {
        var disciplines = new List<Discipline>();
        if (ScrapeHorses) disciplines.Add(Discipline.Horses);
        if (ScrapeGreyhounds) disciplines.Add(Discipline.Greyhounds);
        if (ScrapeHarness) disciplines.Add(Discipline.Harness);

        if (disciplines.Count == 0)
        {
            StatusText = "Select at least one discipline (Horses / Greyhounds / Harness).";
            return;
        }

        var subRequest = new ScrapeSubRequest(disciplines, new List<DateOnly> { DateOnly.FromDateTime(SelectedDate) }, GroupFilter: "");
        await ScrapeDatesAsync(
            new List<ScrapeSubRequest> { subRequest },
            CountryCodeFilter.Trim(),
            CourseNameFilter.Trim());
    }

    /// <summary>
    /// Shared scrape orchestration behind both the manual Scrape button (a single-element
    /// <paramref name="requests"/> list built from <see cref="SelectedDate"/>) and the auto-scrape
    /// timer (<see cref="AutoScrapeTickAsync"/>, one sub-request per enabled country) — one
    /// browser session covers every discipline/date combo across every sub-request, with results
    /// from all of them accumulating into the same <see cref="Meetings"/> grid. Listing (Phase 1)
    /// happens for every sub-request before race-detail scraping (Phase 2) starts for any of them,
    /// so e.g. Australia's and International's meetings both show up together quickly rather than
    /// International only appearing once Australia's full race detail is already done.
    /// </summary>
    /// <param name="isResume">True when called from <see cref="ContinueAsync"/> after a Stop —
    /// skips the usual "clear everything and start fresh" step, so meetings/races already
    /// captured (and this run's original request, in <see cref="_lastScrapeRequest"/>) survive
    /// into this call instead of being wiped.</param>
    private async Task ScrapeDatesAsync(
        List<ScrapeSubRequest> requests, string countryFilter, string courseFilter,
        bool isResume = false)
    {
        var browser = SelectedScraperBrowser;
        if (!ScraperBrowserAvailability.IsInstalled(browser))
        {
            StatusText = $"{browser} isn't available on this PC. {ScraperBrowserAvailability.InstallHint(browser)}";
            LogError("Browser", "", StatusText);
            return;
        }

        // Custom has no fallback bucket — refuse to start rather than fail every upload.
        if (_settings.TargetEnvironment == TargetEnvironment.Custom && string.IsNullOrWhiteSpace(_settings.S3BucketName))
        {
            StatusText = "Custom environment selected — enter a bucket name before scraping.";
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IsBusy = true;
        IsStopping = false;
        if (!isResume)
        {
            Meetings.Clear();
            _lastResults.Clear();
            _raceDetails.Clear();
            _lastScrapeRequest = new ScrapeRequest(requests, countryFilter, courseFilter);
        }
        _canResume = false;
        StatusText = isResume ? "Resuming..." : "Starting browser...";

        IProgress<string> progress = new Progress<string>(msg => StatusText = msg);
        var disciplineFailures = new List<string>();

        // Running totals for auto-export, which now happens per-meeting (see the export call
        // inside the race-detail loop below) rather than once at the very end.
        var totalFileCount = 0;
        var totalMeetingFolderCount = 0;
        var totalS3UploadedCount = 0;
        var totalS3FailedCount = 0;

        // Per-meeting RabbitMQ event publishing (independent, non-fatal notification path — see the
        // publish call in the race-detail loop below). One correlation id is shared by every
        // meeting event from this single scrape run.
        var totalEventsPublishedCount = 0;
        var totalEventsFailedCount = 0;
        var eventCorrelationId = Guid.NewGuid();

        // How many races' tabs run at once within a meeting — see the comment on the race loop
        // below for why this can be >1 at all now, and why it isn't unbounded.
        const int RaceConcurrency = 3;
        using var raceConcurrencyLimiter = new SemaphoreSlim(RaceConcurrency);

        // A meeting counts as fully done once every one of its races has recorded detail AND
        // (whichever of these are actually enabled) its S3 upload/local export has run —
        // evaluated live off current checkbox state and _raceDetails/row flags rather than any
        // separate "done" list, so it works identically whether this is a fresh run or a resume.
        bool RowNeedsUploadOrExport(MeetingRow r) =>
            !r.UploadedToS3 ||
            (AutoExportAfterScrape && !string.IsNullOrWhiteSpace(DownloadFolder) && !r.ExportedLocally) ||
            (_settings.PublishesToRabbitMq && !r.EventPublished);

        // A race that fails (or comes back without a race id) never lands in _raceDetails. Without
        // a cap on passes, the Phase 2 loop below kept re-picking the same meeting and re-running
        // its failed races forever — the progress bar climbing past 100% (400%, 700%, ...) and the
        // run never moving on to the next meeting. Instead, a meeting with any failed race is held
        // back (not uploaded/exported/published), the rest of the meetings carry on, and once
        // they're done it's scraped again from the start. Each meeting gets at most this many full
        // passes (the first plus retries); after that it's delivered with whichever races did
        // succeed, so one permanently broken race can't block it forever.
        const int MaxMeetingAttempts = 3;
        var incompleteMeetingCount = 0;

        bool RowComplete(MeetingRow r) =>
            r.Meeting.Events.All(e => e.Id is not null && _raceDetails.ContainsKey(e.Id));
        bool RowNeedsScrape(MeetingRow r) => !RowComplete(r) && r.ScrapeAttempts < MaxMeetingAttempts;
        bool RowIsDone(MeetingRow r) => !RowNeedsUploadOrExport(r);
        // Scraped at least once, still missing races, retries left: waits for its turn at the end.
        bool RowIsDeferred(MeetingRow r) => r.ScrapeAttempts > 0 && RowNeedsScrape(r);
        string MissingRaceList(MeetingRow r) => string.Join(", ", r.Meeting.Events
            .Where(e => e.Id is null || !_raceDetails.ContainsKey(e.Id))
            .OrderBy(e => e.EventNumber)
            .Select(e => $"R{e.EventNumber}"));

        // The retry round the VPN location was last changed for (0 = none yet this call), so it's
        // changed once at the start of each round of retries rather than before every meeting.
        var lastVpnRotatedRound = 0;

        try
        {
            await using IPuntersScraperService service = new PuntersScraperService();
            await service.InitializeAsync(CreateScraperOptions(), token);

            // Phase 1 — list every requested date/discipline combo's meetings up front (just
            // meeting-list requests, no per-race scraping yet), so the whole list is visible —
            // and reorderable via the grid's Priority Up/Down buttons — before Phase 2 below
            // commits to any particular scrape order. Fetched once per unique (date, discipline)
            // combo even if more than one sub-request wants it (e.g. an Australia sub-request and
            // an International sub-request both wanting Today's Harness) — one fetch already
            // returns every country, so each matching sub-request just applies its own group
            // filter to that one result rather than fetching it again. A combo already fetched on
            // an earlier attempt (isResume, tracked via _lastResults) is skipped rather than
            // re-fetched.
            // Guards against the same real-world meeting being listed twice within one run.
            // Punters' date-tab payloads aren't strictly scoped to the requested day — a tab can
            // include some meetings actually dated an adjacent day (confirmed live: the "Thursday"
            // tab's data included a handful of the previous day's meetings) — so two different
            // date sub-requests in the same run (e.g. International's "Tomorrow" and "Day after
            // tomorrow", both commonly enabled together) can each legitimately list the very same
            // meeting. Without this, the second occurrence sat in the grid forever stuck at 0
            // races/0% detail: Phase 2 below treats a row as already done once every one of its
            // races is in the shared _raceDetails cache (keyed by race id, which the duplicate
            // shares with the original), so it was silently skipped rather than actually
            // processed, and its own RacesWithDetail counter never got the chance to increment.
            // Seeded from whatever's already in Meetings so this also holds across a resume.
            var addedMeetingIds = new HashSet<(Discipline Discipline, string Id)>(
                Meetings.Where(r => r.Meeting.Id is not null).Select(r => (r.DisciplineEnum, r.Meeting.Id!)));

            var uniqueCombos = requests
                .SelectMany(r => r.Dates.SelectMany(date => r.Disciplines.Select(discipline => (date, discipline))))
                .Distinct();
            foreach (var (date, discipline) in uniqueCombos)
            {
                token.ThrowIfCancellationRequested();
                if (isResume && _lastResults.ContainsKey((date, discipline))) continue;

                try
                {
                    var result = await VpnRotator.RunWithRotationOnBlockAsync(
                        () => service.ScrapeMeetingsAsync(discipline, date, progress: progress, cancellationToken: token),
                        progress, token);

                    _lastResults[(date, discipline)] = result;

                    // Every sub-request wanting this combo applies its own group/country/course
                    // filter right away, so nothing downstream (grid, race-detail scraping,
                    // export) ever sees or processes a meeting that doesn't match — this is what
                    // makes the filters actually skip the slow per-race scraping for excluded
                    // meetings, not just hide them.
                    var matchingRequests = requests.Where(r => r.Dates.Contains(date) && r.Disciplines.Contains(discipline)).ToList();
                    var addedAny = false;
                    foreach (var request in matchingRequests)
                    foreach (var group in result.MeetingsGrouped)
                    {
                        if (request.GroupFilter.Length > 0 && group.Group != request.GroupFilter) continue;

                        foreach (var meeting in group.Meetings.Where(m => MatchesFilters(m, countryFilter, courseFilter)))
                        {
                            addedAny = true;
                            if (meeting.Id is not null && !addedMeetingIds.Add((discipline, meeting.Id)))
                            {
                                continue; // already listed under a different date this run
                            }

                            Meetings.Add(MeetingRow.From(discipline, group.Group ?? "", meeting, date));
                        }
                    }

                    if (!addedAny && (countryFilter.Length > 0 || courseFilter.Length > 0 || matchingRequests.Any(r => r.GroupFilter.Length > 0)))
                    {
                        progress.Report($"[P-{discipline.Code()}] {date:yyyy-MM-dd}: No meetings matched the country/course filter.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = $"[P-{discipline.Code()}] {date:yyyy-MM-dd}: Failed: {ex.Message}";
                    disciplineFailures.Add(message);
                    LogError("Meeting list", $"{discipline} {date:yyyy-MM-dd}", ex);
                    StatusText = message;
                }
            }

            // Phase 2 — race every meeting's full detail. Always re-picks whichever unfinished
            // meeting currently sits highest in Meetings (rather than snapshotting an order up
            // front), so the Priority Up/Down buttons have a real, live effect on what gets
            // scraped next — including while this phase is already running.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // Meetings waiting for a retry come last — only once nothing else is left do they
                // get their second (and third) go, fewest attempts first so each round of retries
                // finishes before the next one starts.
                var row = Meetings.FirstOrDefault(r => !RowIsDone(r) && !RowIsDeferred(r))
                          ?? Meetings.Where(r => !RowIsDone(r)).OrderBy(r => r.ScrapeAttempts).FirstOrDefault();
                if (row is null) break;

                var discipline = row.DisciplineEnum;

                if (RowNeedsScrape(row))
                {
                    var isRetry = row.ScrapeAttempts > 0;

                    // First pass: only races this meeting doesn't already have detail for — all of
                    // them on a fresh run, or whatever didn't finish before a Stop on a resume.
                    // Retry: the whole meeting again from the start. What the earlier pass got is set
                    // aside and put back for any race that fails again, so a retry can't leave the
                    // meeting with less than it had.
                    var previousDetails = new Dictionary<string, RaceDetail>();
                    List<RaceEvent> pendingEvents;
                    if (isRetry)
                    {
                        // Every other meeting is done by now, so nothing is waiting on the
                        // connection: change the VPN location before the first retry of this round.
                        // If it can't be changed, retry on the current connection rather than give up.
                        if (row.ScrapeAttempts > lastVpnRotatedRound)
                        {
                            lastVpnRotatedRound = row.ScrapeAttempts;
                            progress.Report("[VPN] Changing the VPN location before retrying the meeting(s) that had failed races...");
                            if (!await VpnRotator.RotateAsync(progress, token))
                            {
                                LogError("VPN", row.MeetingName, "The VPN location could not be changed before retrying.");
                                Notify("Couldn't change the VPN location",
                                    "The VPN location could not be changed, so the failed meeting(s) are being retried on the current connection.");
                            }
                        }

                        pendingEvents = row.Meeting.Events.ToList();
                        foreach (var e in pendingEvents)
                        {
                            if (e.Id is not null && _raceDetails.Remove(e.Id, out var old)) previousDetails[e.Id] = old;
                        }
                        row.RacesWithDetail = 0;
                        row.Note = $"Retrying (attempt {row.ScrapeAttempts + 1}/{MaxMeetingAttempts})";
                        progress.Report(
                            $"[P-{discipline.Code()}] Retrying {row.MeetingName} from the start (attempt {row.ScrapeAttempts + 1}/{MaxMeetingAttempts}).");
                    }
                    else
                    {
                        pendingEvents = row.Meeting.Events
                            .Where(e => e.Id is null || !_raceDetails.ContainsKey(e.Id))
                            .ToList();
                    }

                    // Races that already have detail (from before a Stop) count as processed, so
                    // the bar starts from there and can't overshoot on a resume.
                    row.RacesProcessed = row.RaceCount - pendingEvents.Count;

                    // Races within a meeting are scraped several at a time (see raceConcurrency
                    // below), each in its own tab. This used to be strictly sequential: each
                    // race's full past-run history only arrives via a scroll-triggered lazy load
                    // (ScrapeFullFormsAsync), and Chromium used to throttle that kind of activity
                    // on background/inactive tabs, so whichever tabs weren't in the foreground
                    // silently lost their full form history. That throttling turned out to be
                    // specific to how the browser was being launched — a CDP-attached real
                    // browser process (see PuntersScraperService.InitViaCdpAsync) doesn't hit it
                    // the same way. Confirmed by testing: 3 races concurrently took ~30s total
                    // (vs. sequential, where each race's scroll step alone can take up to 60s) at
                    // ~86% full-form capture (a few runners per batch fall back to their single
                    // lastRun entry rather than the full history — the existing degradation path
                    // below, not a failure). raceConcurrency trades some of that last bit of
                    // capture completeness for a large, real speedup.
                    var raceTasks = pendingEvents.Select(async raceEvent =>
                    {
                        await raceConcurrencyLimiter.WaitAsync(token);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                var detail = await VpnRotator.RunWithRotationOnBlockAsync(
                                    () => service.ScrapeRaceAsync(discipline, row.Meeting, raceEvent, progress, token),
                                    progress, token);
                                if (detail.RaceId is not null) _raceDetails[detail.RaceId] = detail;
                                row.RacesWithDetail++;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                LogError("Race detail", $"{row.MeetingName} {row.Date:yyyy-MM-dd} ({discipline})", ex, $"R{raceEvent.EventNumber}");
                                progress.Report(
                                    $"[P-{discipline.Code()}] Race {raceEvent.EventNumber} ({row.MeetingName}) failed, skipping: {ex.Message}");
                            }

                            row.RacesProcessed++;
                        }
                        finally
                        {
                            raceConcurrencyLimiter.Release();
                        }
                    });
                    try
                    {
                        await Task.WhenAll(raceTasks);
                    }
                    finally
                    {
                        foreach (var (id, old) in previousDetails) _raceDetails.TryAdd(id, old);
                        row.RacesWithDetail = row.Meeting.Events.Count(e => e.Id is not null && _raceDetails.ContainsKey(e.Id));
                    }

                    row.ScrapeAttempts++;
                }

                // Any failed race: hold this meeting back (nothing uploaded, exported or published
                // yet) and move on — it's picked up again after every other meeting is done.
                if (RowIsDeferred(row))
                {
                    var missing = row.RaceCount - row.RacesWithDetail;
                    row.Note = $"{missing} race(s) failed — retry pending ({row.ScrapeAttempts}/{MaxMeetingAttempts})";
                    progress.Report(
                        $"[P-{discipline.Code()}] {row.MeetingName}: {missing} of {row.RaceCount} race(s) failed — " +
                        "skipping this meeting for now, it'll be scraped again from the start after the others.");
                    Notify($"{row.MeetingName}: {missing} race(s) failed",
                        $"{row.MeetingName} ({row.Date:yyyy-MM-dd}): race(s) {MissingRaceList(row)} couldn't be scraped. " +
                        "The other meetings are carrying on without delay. Once they're done, the VPN location will be changed " +
                        $"and this meeting will be scraped again from the start (attempt {row.ScrapeAttempts + 1} of {MaxMeetingAttempts}).",
                        MeetingNotificationKey(row));
                    continue;
                }

                if (!RowComplete(row))
                {
                    incompleteMeetingCount++;
                    row.Note = $"Missing {row.RaceCount - row.RacesWithDetail} race(s) after {MaxMeetingAttempts} attempts";
                    LogError("Incomplete meeting", $"{row.MeetingName} {row.Date:yyyy-MM-dd} ({discipline})",
                        $"Delivered without race(s) {MissingRaceList(row)} after {MaxMeetingAttempts} attempts.");
                    Notify($"{row.MeetingName}: races still missing",
                        $"{row.MeetingName} ({row.Date:yyyy-MM-dd}) still has race(s) {MissingRaceList(row)} missing after {MaxMeetingAttempts} attempts. " +
                        "It was delivered with the races that did succeed.");
                }
                else
                {
                    row.Note = "";
                    // Every race came through (e.g. on a retry): the earlier "race(s) failed" notices
                    // for this meeting are out of date, so take them away.
                    RemoveNotifications(MeetingNotificationKey(row));
                }

                // Generate this meeting's export file name once (and keep it on the row), so the
                // S3 upload and the RabbitMQ event below both reference the exact same name —
                // MeetingFileName uses DateTime.Now, so regenerating it would drift by a second
                // and the event's meetingFileName wouldn't match the file that was actually
                // uploaded, including when a Stop/resume lands between the two steps.
                var meetingFileName = row.MeetingFileName ??= MeetingFileName(discipline);

                // The slug every one of this meeting's S3 objects is prefixed with — computed
                // the same way UploadMeetingToS3Async/ExportMeetingAsync do (deterministic for a
                // given meeting), so the event's meetingSlug matches the actual bucket prefix.
                // Carried in the event because it can't be reconstructed from the meeting name
                // alone (Punters' slug includes the date, e.g. "swan-hill-20260922").
                var meetingSlug = Slugify(row.Meeting.Slug ?? row.Meeting.Name ?? row.Meeting.Id ?? "meeting");

                // Uploaded to S3 independently of the local folder export below (same idea as
                // the Web version's ScrapeSessionService) — so S3 delivery doesn't depend on
                // a download folder being configured at all. Always on — every meeting goes to
                // the selected environment's bucket (see the Dev/Prod toggle). Guarded by
                // UploadedToS3 so a resumed run never uploads the same meeting twice.
                if (!row.UploadedToS3)
                {
                    var (uploaded, failed) = await UploadMeetingToS3Async(discipline, row.Group, row.Meeting, meetingFileName);
                    totalS3UploadedCount += uploaded;
                    totalS3FailedCount += failed;
                    row.UploadedToS3 = true;
                    progress.Report(
                        $"[P-{discipline.Code()}] Uploaded {row.MeetingName} to S3: {uploaded} file(s)." +
                        (failed > 0 ? $" {failed} failed." : ""));
                }

                // Publish a "meeting.scraped" event as soon as this meeting is ready — a
                // parallel, lightweight notification alongside the S3 upload above, never a
                // replacement for it. Only the live per-meeting scrape path publishes; the
                // manual "Export JSON..." path (ExportMeetingAsync) deliberately does not, so
                // re-exporting already-scraped results never re-fires the event. Non-fatal by
                // contract: the publisher never throws, so a broker outage only bumps the
                // failed count and is surfaced in the status text — the scrape is unaffected.
                // Guarded by EventPublished so a resumed run never re-publishes; it's set even
                // on failure (like UploadedToS3), otherwise the row would never count as done.
                if (_settings.PublishesToRabbitMq && !row.EventPublished)
                {
                    // Carry the full S3 object base name (slug-prefixed), matching the uploaded
                    // file exactly — e.g. "swan-hill-20260922-TR-2026-09-22-11-42-50-meeting.json".
                    // The upload above still gets the bare name; it prepends the slug itself.
                    var meetingObjectName = $"{meetingSlug}-{meetingFileName}";
                    var evt = MeetingScrapedEvent.Create(
                        discipline, row.Meeting, eventCorrelationId, _settings.RabbitMqDefaultPriority, meetingObjectName, meetingSlug,
                        MachineIdentity.Current);
                    var publishProgress = new LastMessageProgress(progress);
                    if (await _eventPublisher.PublishMeetingScrapedAsync(evt, publishProgress, token))
                    {
                        totalEventsPublishedCount++;
                    }
                    else
                    {
                        totalEventsFailedCount++;
                        LogError("RabbitMQ", $"{row.MeetingName} {row.Date:yyyy-MM-dd} ({discipline})",
                            publishProgress.Last ?? "The event could not be published.");
                    }
                    row.EventPublished = true;
                }

                // Export this meeting right away instead of waiting for every other
                // meeting/discipline in this run to finish scraping too — so a long
                // multi-meeting scrape has already saved each meeting as soon as it's ready,
                // rather than losing everything scraped so far if the run is interrupted or
                // fails partway through. S3 upload is handled above, not here — passing
                // uploadToS3: false avoids uploading the same file twice. Guarded by
                // ExportedLocally so a resumed run never exports the same meeting twice.
                if (AutoExportAfterScrape && !string.IsNullOrWhiteSpace(DownloadFolder) && !row.ExportedLocally)
                {
                    var exportResult = await ExportMeetingAsync(discipline, row.Group, row.Meeting, DownloadFolder, uploadToS3: false);
                    totalFileCount += exportResult.FileCount;
                    totalMeetingFolderCount += exportResult.MeetingFolderCount;
                    row.ExportedLocally = true;
                    progress.Report($"[P-{discipline.Code()}] Exported {row.MeetingName}: {exportResult.FileCount} file(s).");
                }
            }

            // Progress<T> delivers its messages to the UI thread asynchronously, so the last
            // "[P-x] Exported ..." line can still be queued when the final status below is set —
            // and would then overwrite it (the final "Done..." / missing-races summary, and the
            // Auto Scraper's "Last run" line copied from it). Let anything queued run first.
            await FlushProgressAsync();

            if (_lastResults.Count > 0)
            {
                var totalDateCount = requests.SelectMany(r => r.Dates).Distinct().Count();
                var totalDisciplineCount = requests.SelectMany(r => r.Disciplines).Distinct().Count();
                StatusText = $"Done. {Meetings.Count} meeting(s) loaded from {totalDateCount} date(s) / {totalDisciplineCount} discipline(s), " +
                             $"{_raceDetails.Count} race(s) with full runner detail.";
                SystemSounds.Asterisk.Play();

                // Each meeting was already uploaded to S3 as soon as its races finished scraping
                // (see the upload call in the race-detail loop above) — this just reports the
                // running totals from those per-meeting uploads.
                StatusText += totalS3FailedCount > 0
                    ? $" Uploaded {totalS3UploadedCount} file(s) to S3 ({totalS3FailedCount} failed — see above)."
                    : $" Uploaded {totalS3UploadedCount} file(s) to S3.";

                if (incompleteMeetingCount > 0)
                {
                    StatusText += $" {incompleteMeetingCount} meeting(s) still had missing races after {MaxMeetingAttempts} attempts — delivered as-is, see the Note column.";
                }

                if (_settings.PublishesToRabbitMq)
                {
                    StatusText += totalEventsFailedCount > 0
                        ? $" Published {totalEventsPublishedCount} RabbitMQ event(s) ({totalEventsFailedCount} failed — see above)."
                        : $" Published {totalEventsPublishedCount} RabbitMQ event(s).";
                }

                if (AutoExportAfterScrape)
                {
                    if (string.IsNullOrWhiteSpace(DownloadFolder))
                    {
                        StatusText += " Auto-export skipped — no download folder set.";
                    }
                    else
                    {
                        StatusText += $" Auto-exported {totalFileCount} file(s) across {totalMeetingFolderCount} meeting folder(s) to {DownloadFolder} as each meeting finished.";
                    }
                }
            }
            else if (disciplineFailures.Count > 0)
            {
                // Keep the actual error visible instead of overwriting it with a generic
                // "see status messages above" — StatusText only ever holds the latest message,
                // so there's nowhere else to actually see it once this line replaces it.
                StatusText = "Finished with errors: " + string.Join(" | ", disciplineFailures);
            }
            else
            {
                StatusText = "Finished, but no meetings matched for the selected date/discipline(s)/filters.";
            }
        }
        catch (OperationCanceledException)
        {
            _canResume = true;
            await FlushProgressAsync();
            StatusText = $"Stopped by user. {Meetings.Count} meeting(s) loaded, " +
                          $"{_raceDetails.Count} race(s) with full runner detail before stopping. " +
                          "Click Continue to pick up where it left off.";
        }
        catch (Exception ex)
        {
            StatusText = $"Scrape failed: {ex.Message}";
            LogError("Scrape", "", ex);
        }
        finally
        {
            IsBusy = false;
            IsStopping = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Lets progress messages already queued for the UI thread run, so a status set right
    /// after this isn't overwritten by an older message arriving late.</summary>
    private static async Task FlushProgressAsync() =>
        await Dispatcher.Yield(DispatcherPriority.Background);

    /// <summary>Splits a comma/whitespace-separated ISO2 list (e.g. "AU, NZ") into its codes.
    /// Blank input yields an empty set, meaning "no filter — all countries".</summary>
    private static string[] ParseCountryCodes(string countryFilter) =>
        countryFilter.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

    private static bool MatchesFilters(Meeting meeting, string countryFilter, string courseFilter)
    {
        var countryCodes = ParseCountryCodes(countryFilter);
        if (countryCodes.Length > 0)
        {
            var iso2 = meeting.Venue?.Country?.Iso2;
            if (iso2 is null || !countryCodes.Any(code => string.Equals(iso2, code, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (courseFilter.Length > 0)
        {
            if (meeting.Name is null || meeting.Name.IndexOf(courseFilter, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
        }

        return true;
    }

    private bool CanScrape() => !IsBusy;

    /// <summary>
    /// Exports everything scraped, always organized meeting-wise: one subfolder per meeting
    /// (named after its course), containing that meeting's "...-meeting.json" file plus a
    /// separate "R{n}-...-DataDump.json" file for each of its races that has runner detail.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportJsonAsync()
    {
        if (_lastResults.Count == 0)
        {
            StatusText = "Nothing to export yet — run a scrape first.";
            return;
        }

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose a folder to save the scraped JSON files",
            SelectedPath = DownloadFolder,
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;

        // Remember the chosen folder as the new default for next time (manual or auto).
        DownloadFolder = dialog.SelectedPath;

        var result = await ExportJsonToFolderAsync(dialog.SelectedPath);
        StatusText = $"Exported {result.FileCount} file(s) across {result.MeetingFolderCount} meeting folder(s) to {dialog.SelectedPath}." +
                     FormatS3Suffix(result);
    }

    private readonly record struct ExportResult(int FileCount, int MeetingFolderCount, int S3UploadedCount, int S3FailedCount);

    private static string FormatS3Suffix(ExportResult result)
    {
        if (result.S3UploadedCount == 0 && result.S3FailedCount == 0) return "";
        var suffix = $" Uploaded {result.S3UploadedCount} file(s) to S3.";
        if (result.S3FailedCount > 0) suffix += $" {result.S3FailedCount} S3 upload(s) failed — see above.";
        return suffix;
    }

    private async Task<ExportResult> ExportJsonToFolderAsync(string targetFolder)
    {
        var meetingFolderCount = 0;
        var fileCount = 0;
        var s3UploadedCount = 0;
        var s3FailedCount = 0;

        foreach (var ((_, discipline), result) in _lastResults)
        {
            foreach (var group in result.MeetingsGrouped)
            {
                foreach (var meeting in group.Meetings)
                {
                    var meetingResult = await ExportMeetingAsync(discipline, group.Group ?? "", meeting, targetFolder, uploadToS3: true);
                    fileCount += meetingResult.FileCount;
                    meetingFolderCount += meetingResult.MeetingFolderCount;
                    s3UploadedCount += meetingResult.S3UploadedCount;
                    s3FailedCount += meetingResult.S3FailedCount;
                }
            }
        }

        return new ExportResult(fileCount, meetingFolderCount, s3UploadedCount, s3FailedCount);
    }

    /// <summary>
    /// Exports a single meeting (its "...-meeting.json" plus one "R{n}-...-DataDump.json" per
    /// race that already has runner detail scraped) — the shared unit of work behind both the
    /// manual "Export JSON..." button (<see cref="ExportJsonToFolderAsync"/>, looping over every
    /// meeting from the last scrape) and per-meeting auto-export (called directly from
    /// <see cref="ScrapeAsync"/> as soon as each meeting's races finish, rather than waiting for
    /// the whole scrape to complete).
    /// </summary>
    /// <param name="uploadToS3">Whether this call should also upload to S3. The per-meeting
    /// export during a live scrape passes false, since S3 upload there is handled independently
    /// (see <see cref="UploadMeetingToS3Async"/>) to avoid uploading the same file twice; only the
    /// manual "Export JSON..." button passes true.</param>
    /// <param name="details">Race detail to write out, keyed by raceId. Defaults to the main
    /// scraper's <see cref="_raceDetails"/>; the Race by Race tab passes its own so the two never
    /// mix.</param>
    private async Task<ExportResult> ExportMeetingAsync(
        Discipline discipline, string group, Meeting meeting, string targetFolder, bool uploadToS3,
        IReadOnlyDictionary<string, RaceDetail>? details = null)
    {
        details ??= _raceDetails;
        var fileCount = 0;
        var s3UploadedCount = 0;
        var s3FailedCount = 0;

        var meetingFolderName = Slugify(meeting.Slug ?? meeting.Name ?? meeting.Id ?? "meeting");
        // {targetFolder}\{meeting date}\{meeting}. The date is the meeting's own local race date
        // (not the scrape date), so a re-scrape of the same meeting lands in the same folder.
        var dateFolderName = DateOnly.TryParse(meeting.MeetingDateLocal, out var meetingDate)
            ? meetingDate.ToString("yyyy-MM-dd")
            : DateTime.Today.ToString("yyyy-MM-dd");
        var meetingFolder = Path.Combine(targetFolder, dateFolderName, meetingFolderName);
        Directory.CreateDirectory(meetingFolder);

        // Required top-level shape for TroyenRaceIngestor: data.meetingsGrouped[].{group,meetings[]}.
        var meetingPayload = new
        {
            data = new
            {
                meetingsGrouped = new[]
                {
                    new { group, meetings = new[] { BuildMeetingExport(meeting) } }
                }
            }
        };

        if (await WriteAndMaybeUploadAsync(meetingFolder, meetingFolderName, MeetingFileName(discipline), meetingPayload, uploadToS3))
            s3UploadedCount++;
        else if (uploadToS3)
            s3FailedCount++;
        fileCount++;

        foreach (var raceEvent in meeting.Events)
        {
            if (raceEvent.Id is null || !details.TryGetValue(raceEvent.Id, out var detail))
                continue;

            if (await WriteAndMaybeUploadAsync(meetingFolder, meetingFolderName, DataDumpFileName(detail.RaceNumber), detail, uploadToS3))
                s3UploadedCount++;
            else if (uploadToS3)
                s3FailedCount++;
            fileCount++;
        }

        return new ExportResult(fileCount, 1, s3UploadedCount, s3FailedCount);
    }

    /// <summary>Writes one file locally (nested under its meeting folder, as always), and if
    /// <paramref name="uploadToS3"/> is set, also uploads the same content directly into the S3
    /// bucket's configured folder — flat, with the meeting slug folded into the filename instead
    /// of a per-meeting prefix, purely so files from different meetings can't collide once there's
    /// no folder nesting to keep them apart.</summary>
    /// <returns>true if an S3 upload was attempted and succeeded.</returns>
    private async Task<bool> WriteAndMaybeUploadAsync(string localFolder, string meetingFolderName, string fileName, object payload, bool uploadToS3)
    {
        var json = JsonSerializer.Serialize(payload, ScraperJsonOptions.Write);
        File.WriteAllText(Path.Combine(localFolder, fileName), json);

        if (!uploadToS3) return false;

        try
        {
            await S3JsonUploader.UploadAsync(_settings, $"{meetingFolderName}-{fileName}", json);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"S3 upload failed for {fileName}: {ex.Message}";
            LogError("S3 upload", $"{meetingFolderName}-{fileName}", ex);
            return false;
        }
    }

    /// <summary>Uploads a single meeting straight to S3 (no local temp folder involved) — called
    /// directly from <see cref="ScrapeDatesAsync"/> as soon as each meeting's races finish,
    /// independent of local folder export, mirroring the Web version's
    /// ScrapeSessionService.UploadMeetingToS3Async.</summary>
    private async Task<(int uploaded, int failed)> UploadMeetingToS3Async(Discipline discipline, string group, Meeting meeting, string meetingFileName)
    {
        var meetingFolderName = Slugify(meeting.Slug ?? meeting.Name ?? meeting.Id ?? "meeting");
        var uploaded = 0;
        var failed = 0;

        var meetingPayload = new
        {
            data = new
            {
                meetingsGrouped = new[]
                {
                    new { group, meetings = new[] { BuildMeetingExport(meeting) } }
                }
            }
        };

        var (u, f) = await UploadJsonToS3Async(meetingFolderName, meetingFileName, meetingPayload);
        uploaded += u; failed += f;

        foreach (var raceEvent in meeting.Events)
        {
            if (raceEvent.Id is null || !_raceDetails.TryGetValue(raceEvent.Id, out var detail))
                continue;

            (u, f) = await UploadJsonToS3Async(meetingFolderName, DataDumpFileName(detail.RaceNumber), detail);
            uploaded += u; failed += f;
        }

        return (uploaded, failed);
    }

    private async Task<(int uploaded, int failed)> UploadJsonToS3Async(string meetingFolderName, string fileName, object payload)
    {
        var json = JsonSerializer.Serialize(payload, ScraperJsonOptions.Write);
        try
        {
            await S3JsonUploader.UploadAsync(_settings, $"{meetingFolderName}-{fileName}", json);
            return (1, 0);
        }
        catch (Exception ex)
        {
            StatusText = $"S3 upload failed for {fileName}: {ex.Message}";
            LogError("S3 upload", $"{meetingFolderName}-{fileName}", ex);
            return (0, 1);
        }
    }

    private bool CanExport() => !IsBusy && _lastResults.Count > 0;

    // "{TR|GR|HR}-{yyyy-MM-dd}-{HH-mm-ss}-meeting.json" — TroyenRaceIngestor only recognizes
    // those exact TR/GR/HR prefixes.
    private static string MeetingFileName(Discipline discipline) =>
        $"{discipline.FilePrefix()}-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}-meeting.json";

    // "R{n}-{yyyyMMddHHmmss}-DataDump.json"
    private static string DataDumpFileName(int raceNumber) =>
        $"R{raceNumber}-{DateTime.Now:yyyyMMddHHmmss}-DataDump.json";

    /// <summary>
    /// Builds a meeting matching TroyenRaceIngestor's MeetingFileDto shape exactly (field
    /// names/nesting).
    /// </summary>
    private object BuildMeetingExport(Meeting meeting) => new
    {
        id = meeting.Id,
        name = meeting.Name,
        meetingDateUtc = meeting.MeetingDateUtc,
        meetingDateLocal = meeting.MeetingDateLocal,
        meetingType = meeting.MeetingType,
        meetingCategory = meeting.MeetingCategory,
        meetingStage = meeting.MeetingStage,
        isFuture = meeting.IsFuture ?? IsMeetingInFuture(meeting),
        tabStatus = meeting.TabStatus,
        state = meeting.State,
        slug = meeting.Slug,
        trackComments = meeting.TrackComments,
        penetrometer = meeting.Penetrometer,
        railPosition = meeting.RailPosition,
        isAbandoned = meeting.IsAbandoned ?? false,
        showSpeedMaps = meeting.ShowSpeedMaps ?? true,
        showSectionals = meeting.ShowSectionals ?? true,
        showOdds = meeting.ShowOdds ?? true,
        venue = meeting.Venue,
        events = meeting.Events.Select(e => new
        {
            id = e.Id,
            meetingId = e.MeetingId ?? meeting.Id,
            slug = e.Slug,
            name = e.Name,
            startTime = e.StartTime,
            eventNumber = e.EventNumber,
            eventClass = e.EventClass,
            status = e.Status,
            distance = e.Distance,
            starters = e.Starters,
            isResulted = e.IsResulted,
            isAbandoned = e.IsAbandoned,
            racePrizeMoney = e.RacePrizeMoney,
            trackCondition = e.TrackCondition,
            weather = e.Weather,
            entryConditions = e.EntryConditions,
            prizeMoney = e.PrizeMoney
        })
    };

    private static bool IsMeetingInFuture(Meeting meeting) =>
        !DateOnly.TryParse(meeting.MeetingDateLocal, out var d) || d >= DateOnly.FromDateTime(DateTime.Today);

    private static string Slugify(string value)
    {
        var chars = value.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var slug = new string(chars);
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return slug.Trim('-');
    }
}
