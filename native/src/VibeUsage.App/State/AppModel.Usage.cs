using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.App.Panel;
using VibeUsage.Backend;
using VibeUsage.Display;
using UsageBucket = VibeUsage.Display.UsageBucket;
using UsageNames = VibeUsage.Display.UsageNames;

namespace VibeUsage.App.State;

/// <summary>
/// Dashboard selection and presentation. The Rust backend owns the network cache,
/// coalesces foreground and speculative reads, and reports activity separately.
/// </summary>
internal sealed partial class AppModel
{
    /// <summary>
    /// One period's read: its query, its range, and the key it counts under —
    /// the account generation, the zone and, for 今天 and 24H, the local day
    /// at the time of asking. A result never counts for another key (another
    /// account, or the next day for the same query).
    /// </summary>
    private sealed record UsageRead(UsageQuery Query, UsageRange Range, UsageReadKey Key);

    private sealed class PeriodResult(UsageRead read, UsageData data)
    {
        public UsageRead Read { get; } = read;
        public ulong? ReadId { get; } = data.DesktopReadId;
        public UsageBucket[] Buckets { get; } = DisplayMapping.Buckets(data);
        public UsageNames? Names { get; } = DisplayMapping.Names(data.Names);
        public bool HasAnyData { get; } = data.HasAnyData;
        private readonly UsageSession[] sessions = data.Sessions ?? Array.Empty<UsageSession>();
        private UsageAmount? classicTotal;

        public UsageAmount ClassicTotal(DateTimeOffset now, TimeZoneInfo zone) =>
            classicTotal ??= ClassicUsage.UnfilteredTotal(Buckets, Read.Range, now, zone);

        public IEnumerable<ClassicSession> Sessions()
        {
            foreach (var s in sessions)
                if (DateTimeOffset.TryParse(s.FirstMessageAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start))
                    yield return new(start, s.Hostname, s.Source, s.Project, s.ActiveSeconds);
        }
        private UsageDisplaySnapshot? unfiltered, filtered;
        private UsageFilters? lastFilters;

        public UsageDisplaySnapshot Figures(DateTimeOffset now, TimeZoneInfo zone, UsageFilters? filters = null)
        {
            if (filters == null || (filters.Sources.Count == 0 && filters.Models.Count == 0 && filters.Hostnames.Count == 0))
                return unfiltered = unfiltered?.AtTime(now) ?? new(Buckets, Read.Range, now, zone, names: Names);
            if (lastFilters == null || !lastFilters.SameActivityConditions(filters) || !lastFilters.Models.SetEquals(filters.Models))
                filtered = null;
            lastFilters = filters;
            return filtered = filtered?.AtTime(now) ?? new(Buckets, Read.Range, now, zone, filters, Names);
        }
    }

    private readonly UsageFiguresKeeper keeper = new();
    private readonly HashSet<UsageReadKey> finishedReads = [];
    private readonly Dictionary<ActivityReadKey, (ulong? Id, ActivityReport Report)> reports = [];
    private ActivityReadKey? requestedActivity;
    private ActivityReadKey? pendingActivity;
    private UsageRead? pendingRead;
    /// <summary>Each period's latest result under its own key: a period answered late never replaces the selected one's.</summary>
    private readonly Dictionary<UsageReadKey, PeriodResult> results = [];
    private long displayContext;
    private UsageReadKey? displayScope;
    private readonly Dictionary<UsageQuery, UsageRead> displayReads = [];
    /// <summary>The result the cards drew last: what a faded card and the filter menu keep while the selection is read.</summary>
    private UsageReadKey? shownKey;
    private long accountGeneration;
    private (bool Linked, string Server, string? Key)? account;
    /// <summary>Opens whose account check (<c>get_app_status</c>) has not answered: no figures until it has.</summary>
    private int accountChecks;
    /// <summary>The local day the panel last read on (open or day change), for the re-read at midnight.</summary>
    private DateOnly? readDay;
    private bool waitingForStartupUsage;
    private (UsageReadKey Key, UsageAmount Total)? todayTray;

    // The tray also accepts a days=1 startup snapshot, counted from local
    // midnight. Only a matching panel query may populate the panel's cache.
    private UsageAmount UnfilteredTotal(UsageData data, UsageRange range) =>
        new UsageDisplaySnapshot(DisplayMapping.Buckets(data), range, Now, Zone).Total;

    public string TrayTooltip()
    {
        if (!IsConfigured || waitingForStartupUsage || Settings is not { } settings) return AppIdentity.Product;
        var parts = new List<string> { AppIdentity.Product };
        var key = KeyFor(Panel.Range, Now);
        UsageAmount? total = null;
        if (accountChecks == 0 && (settings.ShowCostInTray || settings.ShowTokensInTray))
        {
            if (results.TryGetValue(key, out var current))
            {
                total = Classic ? current.ClassicTotal(Now, Zone) : current.Figures(Now, Zone).Total;
            }
            else if (todayTray is { } today && today.Key == key) total = today.Total;
        }
        if (total is { } t)
        {
            if (settings.ShowCostInTray) parts.Add(RecentUsageNumber.Cost(t.Cost));
            if (settings.ShowTokensInTray) parts.Add(RecentUsageNumber.Tokens(t.TotalTokens) + " tokens");
        }
        if (Sync.Status == "syncing") parts.Add("同步中…");
        else if (Sync.Status == "error") parts.Add(Sync.Message ?? "同步出错");
        else if (LastSuccessfulSync is { } at) parts.Add("上次同步 " + SyncLabel.Relative(at, Now));
        return string.Join(" · ", parts);
    }

    /// <summary>The clock the panel reads. The demo fixes it (today 15:42), as the Mac renders do.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    public DateTimeOffset Now => Clock();

    public TimeZoneInfo Zone => TimeZoneInfo.Local;

    /// <summary>Synthetic clock-aligned activity for screenshot scenes.</summary>
    public Func<UsageRange, UsageFilters, ActivityState>? ActivitySource { get; set; }

    /// <summary>The backend query of the selected period.</summary>
    public UsageQuery SelectionQuery => UsageQueries.For(Panel.Range, Now, Zone);

    private UsageReadKey KeyFor(UsageRange range, DateTimeOffset now) => UsageReadKey.For(accountGeneration, range, now, Zone);

    private UsageRead SelectionRead() => new(SelectionQuery, Panel.Range, KeyFor(Panel.Range, Now));

    // A queued event can reach the UI after another click. Keep the original read key
    // for every requested range (including custom dates) and the five prefetch candidates.
    private long ContextFor(UsageRead read)
    {
        var now = Now;
        var scope = KeyFor(UsageRange.Today, now);
        if (displayScope != scope)
        {
            displayScope = scope;
            displayContext++;
            displayReads.Clear();
            foreach (var range in UsageRange.QuickPeriods)
            {
                var query = UsageQueries.For(range, now, Zone);
                displayReads[query] = new(query, range, KeyFor(range, now));
            }
        }
        displayReads[read.Query] = read;
        return displayContext;
    }

    private bool InDisplayContext(long context) =>
        !disposed && context == displayContext && displayScope == KeyFor(UsageRange.Today, Now);

    private UsageRead? ReadForEvent(UsageQuery query, long? context)
    {
        if (context is { } id)
            return InDisplayContext(id) ? displayReads.GetValueOrDefault(query) : null;
        if (pendingRead is { } pending && pending.Query == query) return pending;
        return query == SelectionQuery ? SelectionRead() : null;
    }

    /// <summary>The local day, as the read keys count it.</summary>
    private DateOnly Today(DateTimeOffset? at = null) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at ?? Now, Zone).DateTime);

    /// <summary>The selected period is being read.</summary>
    public bool UsageReadPending => pendingRead?.Key == KeyFor(Panel.Range, Now);
    private UsageRead? classicRefreshing;
    public bool ClassicLoading => UsageReadPending || classicRefreshing?.Key == KeyFor(Panel.Range, Now);
    private readonly Dictionary<UsageReadKey, string> errors = [];
    public string? ClassicError => errors.GetValueOrDefault(KeyFor(Panel.Range, Now));
    public bool? ClassicHasData => accountChecks == 0 ? Shown?.HasAnyData : null;
    public ClassicUsage ClassicFigures(UsageRange? displayRange = null) => new(LoadedBuckets, Shown?.Sessions() ?? Array.Empty<ClassicSession>(),
        UsageNames, ClassicFilters, displayRange ?? Panel.Range, Now, Zone);

    /// <summary>The server's names for tools and models of the shown usage.</summary>
    public UsageNames? UsageNames => Shown?.Names;

    /// <summary>The shown usage's buckets (the filter menu lists its terminals, tools and models).</summary>
    public IReadOnlyList<UsageBucket> LoadedBuckets => Shown?.Buckets ?? [];

    /// <summary>The selected period's result, else the one drawn before it (never another day's 今天 or 24H).</summary>
    private PeriodResult? Shown
    {
        get
        {
            var now = Now;
            if (results.TryGetValue(KeyFor(Panel.Range, now), out var selected)) return selected;
            var today = Today(now);
            return shownKey is { } k && (k.LocalDay == null || k.LocalDay == today) && results.TryGetValue(k, out var drawn) ? drawn : null;
        }
    }

    /// <summary>
    /// What the usage cards show (loading blocks, figures, faded figures or
    /// 「—」), with the effective filters. Results keep the key of their
    /// read, so yesterday's 今天 or 24H never pass for today's (Mac
    /// <c>loadedRange(at:)</c>), nor another account's. While an open checks
    /// the account, loading blocks: the previous account's figures never
    /// show before the check says the account is the same.
    /// </summary>
    public UsageFigures Figures(DateTimeOffset now)
    {
        if (accountChecks > 0) return new(FiguresState.Loading, null);
        var key = KeyFor(Panel.Range, now);
        LoadedUsage? loaded = results.TryGetValue(key, out var r) ? new(key, r.Figures(now, Zone, Panel.EffectiveFilters(Enabled))) : null;
        return keeper.Resolve(key, loaded, pendingRead?.Key == key, finishedReads.Contains(key), now, Zone);
    }

    /// <summary>Active time for the period of the last figures read (what a faded card still shows).</summary>
    public ActivityState ActivityForShown() => Activity(Shown?.Read.Range ?? Panel.Range);

    public ActivityState Activity() => Activity(Panel.Range);

    private ActivityReadKey ActivityKey(UsageRange range) =>
        new(KeyFor(range, Now), Classic ? new() : Panel.EffectiveFilters(Enabled));

    private ActivityState Activity(UsageRange range)
    {
        if (accountChecks > 0) return new(null, true);
        if (ActivitySource != null) return ActivitySource(range, Panel.EffectiveFilters(Enabled));
        var key = ActivityKey(range);
        reports.TryGetValue(key, out var report);
        return new(report.Report, report.Report == null && pendingActivity == key);
    }

    private ActivityFilters RequestActivity(ActivityReadKey key)
    {
        requestedActivity = pendingActivity = key;
        return new(key.Sources.ToArray(), key.Hostnames.ToArray());
    }

    private void UpdateActivityFilters()
    {
        var key = ActivityKey(Panel.Range);
        if (Classic || !IsConfigured || requestedActivity == null || key == requestedActivity) return;
        var filters = RequestActivity(key);
        Run(() => backend.ChangeFiltersAsync(SelectionQuery, filters), "change_filters");
    }

    private bool ReceiveActivity(ActivitySnapshot snapshot, UsageRead read)
    {
        var key = new ActivityReadKey(read.Key, new UsageFilters(snapshot.Filters.Sources, null, snapshot.Filters.Hostnames));
        if (pendingActivity == key) pendingActivity = null;
        if (reports.TryGetValue(key, out var old) && snapshot.DesktopReadId is { } id && old.Id >= id) return false;
        if (snapshot.Data is { } data)
            reports[key] = (snapshot.DesktopReadId, new ActivityReport(
                new ActivityTime(data.ActiveSeconds, data.WorkSeconds, data.Parallel),
                data.Series.Select(p => new ActivityPeriod(p.PeriodStart, p.ActiveSeconds, p.WorkSeconds)).ToArray(),
                data.FirstBucketStart, read.Range.Bounds(Now, Zone).Start, read.Range.Hourly, Zone, data.Since));
        return key == ActivityKey(Panel.Range);
    }

    // Unselected reads warm only their own cards. Mapping and grouping thousands of buckets
    // here keeps them off the UI thread and out of the first selection of a prefetched period.
    private async void ReceiveShortcut(ShortcutSnapshot shortcut)
    {
        if (!InDisplayContext(shortcut.Context)) return;
        var query = shortcut.Usage?.Query ?? shortcut.Activity?.Query;
        if (query == null || !displayReads.TryGetValue(query, out var read)) return;
        if (shortcut.Activity is { } activity)
        {
            if (ReceiveActivity(activity, read)) NotifyChanged(usageOnly: true);
            return;
        }
        if (shortcut.Usage is not { } usage) return;
        var now = Now;
        var zone = Zone;
        var filters = Panel.EffectiveFilters(Enabled);
        var prepared = await Task.Run(() =>
        {
            var result = new PeriodResult(read, usage.Data);
            result.Figures(now, zone);
            result.Figures(now, zone, filters);
            return result;
        });
        if (InDisplayContext(shortcut.Context) && Accept(read, usage.Data, prepared) && read.Range == Panel.Range) NotifyChanged(usageOnly: true);
    }

    // -- account ------------------------------------------------------------------------------

    /// <summary>
    /// The linked account and server as the backend reports them (a local
    /// read). A change — another key or server through the shared config, an
    /// unlink — drops every result of the previous account (shown, kept,
    /// pending and on its way) and the terminals picked in the filter (that
    /// account's machines).
    /// </summary>
    private void ApplyStatus(AppStatus status)
    {
        Status = status;
        if (!status.Configured) waitingForStartupUsage = false;
        var next = (status.Configured, status.ApiUrl, status.ApiKeyDisplay);
        if (account is { } previous && previous != next)
        {
            accountGeneration++;
            if (!Linking) LinkError = null;
            results.Clear();
            reports.Clear();
            requestedActivity = pendingActivity = null;
            todayTray = null;
            shownKey = null;
            pendingRead = null;
            finishedReads.Clear();
            ClassicFilters.Clear();
            errors.Clear();
            if (Panel.Filters.Hostnames.Count > 0) Panel.Filters = new(Panel.Filters.Sources, Panel.Filters.Models);
            ShellLog.Write("usage: account or server changed, figures and terminal filter dropped");
        }
        account = next;
    }

    private async Task RefreshAccountAsync()
    {
        try
        {
            var status = await backend.GetAppStatusAsync();
            ApplyStatus(status);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"get_app_status failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
        }
    }

    // -- reads ----------------------------------------------------------------------------

    /// <summary>A usage result from the backend's event or the start-up cache: it counts for the read waiting on it, or the selection.</summary>
    private void ReceiveUsage(UsageSnapshot? snapshot)
    {
        if (snapshot == null) return;
        var read = ReadForEvent(snapshot.Query, snapshot.Context);
        if (snapshot.Context != null && read == null) return;
        waitingForStartupUsage = false;
        if (read != null) Accept(read, snapshot.Data);
        else if (Panel.Range.Period == Period.Today && CoversToday(snapshot.Query))
            todayTray = (KeyFor(UsageRange.Today, Now), UnfilteredTotal(snapshot.Data, UsageRange.Today));
    }

    // Either a rolling day or a read from an earlier midnight covers today.
    private bool CoversToday(UsageQuery query) => query is UsageQuery.Days { Count: 1 }
        || query is UsageQuery.From from && DateTimeOffset.TryParse(from.FromIso, out var start)
            && start <= UsageRange.Today.Bounds(Now, Zone).Start;

    private bool Accept(UsageRead read, UsageData data, PeriodResult? prepared = null)
    {
        if (read.Key.AccountGeneration != accountGeneration || read.Key.TimeZoneId != Zone.Id) return false;
        var today = Today();
        if (read.Key.LocalDay is { } day && day != today) return false;
        if (data.DesktopReadId is { } id && results.TryGetValue(read.Key, out var existing) && existing.ReadId >= id) return false;
        waitingForStartupUsage = false;
        foreach (var old in results.Keys.Where(k => k.LocalDay is { } d && d != today).ToArray()) results.Remove(old);
        results[read.Key] = prepared ?? new PeriodResult(read, data);
        errors.Remove(read.Key);
        finishedReads.Add(read.Key);
        if (read.Key == KeyFor(Panel.Range, Now)) shownKey = read.Key;
        if (pendingRead?.Key == read.Key) pendingRead = null;
        return true;
    }

    /// <summary>A read ended without figures (its error event, or the command failed). Earlier figures of the period stay.</summary>
    private void Fail(UsageRead read, string? error = null)
    {
        if (read.Key.AccountGeneration != accountGeneration) return;
        finishedReads.Add(read.Key);
        if (error != null) errors[read.Key] = error;
        if (pendingRead?.Key == read.Key) pendingRead = null;
    }

    /// <summary>
    /// On a real open: check the account (local), then tell the backend
    /// with the selected period and effective filters. The backend sends
    /// results as events. Its local bucket snapshot also covers a result
    /// available before the event reached this window.
    /// </summary>
    private async void ReadOnOpen()
    {
        accountChecks++;
        try
        {
            await RefreshAccountAsync();
        }
        finally
        {
            accountChecks--;
        }
        RememberDay(Today());
        var read = SelectionRead();
        bool have = results.ContainsKey(read.Key);
        bool waits = IsConfigured && !have;
        if (have) shownKey = read.Key;
        if (waits) pendingRead = read;
        var activityKey = ActivityKey(read.Range);
        var filters = RequestActivity(activityKey);
        NotifyChanged();
        try
        {
            await backend.PanelOpenedAsync(read.Query, filters, ContextFor(read), Classic);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"panel_opened failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
            Set(() => { if (pendingActivity == activityKey) pendingActivity = null; if (waits) Fail(read, ActionError(ex)); });
            return;
        }
        if (!waits || pendingRead?.Key != read.Key) return;
        try
        {
            var cached = await backend.CachedUsageAsync();
            if (cached is { } c && c.Query == read.Query && pendingRead?.Key == read.Key) Set(() => Accept(read, c.Data));
        }
        catch (Exception ex)
        {
            ShellLog.Write($"cached_usage failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
        }
    }

    private void RememberDay(DateOnly today)
    {
        if (readDay == today) return;
        readDay = today;
        bool Expired(UsageReadKey key) => key.LocalDay is { } day && day != today;
        foreach (var key in results.Keys.Where(Expired).ToArray()) results.Remove(key);
        foreach (var key in reports.Keys.Where(k => Expired(k.Usage)).ToArray()) reports.Remove(key);
        finishedReads.RemoveWhere(Expired);
    }

    /// <summary>
    /// The panel's 30-second clock while it is up: on a new local day, the
    /// selected period is read again, once (Mac <c>calendarDayDidChange</c>
    /// with the panel visible). 今天 and 24H then count for the new day.
    /// </summary>
    public void PanelClockTick()
    {
        var today = Today();
        if (readDay is not { } day || day == today) return;
        RememberDay(today);
        if (!IsConfigured) return;
        ShellLog.Write("usage: new day, reading the period again");
        var read = SelectionRead();
        if (!results.ContainsKey(read.Key)) pendingRead = read;
        ReadUsage(read);
    }

    private async void ReadUsage(UsageRead read, bool selectionChanged = false)
    {
        var key = ActivityKey(read.Range);
        var filters = RequestActivity(key);
        bool classic = Classic;
        if (classic && IsConfigured) classicRefreshing = read;
        if (selectionChanged || classic) NotifyChanged(usageOnly: true);
        try
        {
            results.TryGetValue(read.Key, out var current);
            var data = await backend.SelectPeriodAsync(read.Query, filters, current?.ReadId, ContextFor(read), classic);
            if (!disposed && data != null && Accept(read, data)) NotifyChanged(usageOnly: true);
        }
        catch (Exception ex)
        {
            if (!IsConfigured) return;
            ShellLog.Write($"select_period failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
            Set(() => Fail(read, ActionError(ex)), usageOnly: true);
        }
        finally
        {
            if (ReferenceEquals(classicRefreshing, read))
            {
                classicRefreshing = null;
                if (!disposed && Classic) NotifyChanged(usageOnly: true);
            }
        }
    }

    // -- actions --------------------------------------------------------------------------

    /// <summary>A period from the title row or the time menu: read it (the backend reuses a fresh result).</summary>
    public void SelectPeriod(UsageRange range)
    {
        if (range == Panel.Range) return;
        Panel.Range = range;
        var read = SelectionRead();
        bool cached = results.ContainsKey(read.Key);
        ShellLog.Write($"usage period {range.Label}{(range.Period == Period.Custom ? " " + range.ChipLabel : "")} cachedUsage={cached} cachedActivity={reports.ContainsKey(ActivityKey(range))} checkingAccount={accountChecks > 0}");
        // A result of this period already here shows at once (Mac paints the cached answer with the selection) while it is read again.
        if (cached) shownKey = read.Key;
        else pendingRead = read;
        ReadUsage(read, selectionChanged: true);
    }

    public void SetFilters(UsageFilters filters)
    {
        Panel.Filters = filters;
        UpdateActivityFilters();
        ShellLog.Write($"usage filters terminal={filters.Hostnames.Count} tool={filters.Sources.Count} model={filters.Models.Count}");
        NotifyChanged(usageOnly: true);
    }

    public void ApplyClassicRange(UsageRange range)
    {
        if (range != Panel.Range) SelectPeriod(range);
        else if (!ClassicLoading) ReadUsage(SelectionRead());
    }

    private Task recentUsageMetricSave = Task.CompletedTask;

    public Task SetHeroAsync(Hero hero)
    {
        if (Classic || Panel.Hero == hero) return recentUsageMetricSave;
        Panel.Hero = hero;
        recentUsageMetricSave = SaveRecentUsageMetricAsync(recentUsageMetricSave, hero);
        ShellLog.Write($"usage hero {hero}");
        NotifyChanged(usageOnly: true);
        return recentUsageMetricSave;
    }

    private async Task SaveRecentUsageMetricAsync(Task previous, Hero hero)
    {
        // The backend can execute independent commands out of order.
        await previous;
        try
        {
            await backend.UpdateSettingAsync(SettingChange.RecentUsageMetric(DisplayMapping.Backend(hero)));
        }
        catch (Exception ex)
        {
            ShellLog.Write($"save recent usage metric failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
        }
    }

    public void ToggleHeroUnit()
    {
        Panel.ToggleHeroUnit();
        ShellLog.Write($"usage unit cny={Panel.UsesCny} chineseTokens={Panel.UsesChineseTokens}");
        NotifyChanged(usageOnly: true);
    }

    public void SetMetric(Dimension card, Metric metric)
    {
        if (Panel[card] == metric) return;
        Panel[card] = metric;
        ShellLog.Write($"details {card} by {metric}");
        NotifyChanged(usageOnly: true);
    }
}
