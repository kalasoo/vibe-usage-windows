using System;
using System.Collections.Generic;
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
/// 近期消耗 and 展开详情 (#96): the selected period's usage and what the
/// cards show of it (Mac <c>AppState</c>'s usage reads and
/// <c>UsageFiguresKeeper</c>). Reads go through the backend's existing
/// commands at the moments the product already reads: the selected period
/// when the panel opens (<c>panel_opened</c> only), a period the user picks
/// (<c>fetch_usage</c>, as the Tauri panel does), and the selected period
/// again when the day changes under an open panel (Mac
/// <c>calendarDayDidChange</c>). The backend keeps the period and reuses a
/// result under a minute old. Prefetching other periods,
/// the usage cache and active time are backend work awaiting the
/// maintainer's approval; until then active time comes only from the demo.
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

    private readonly UsageFiguresKeeper keeper = new();
    private readonly HashSet<UsageReadKey> finishedReads = [];
    /// <summary>Reads of <c>fetch_usage</c> not answered yet: asking for the same period again waits for them.</summary>
    private readonly HashSet<UsageReadKey> inFlight = [];
    private UsageRead? pendingRead;
    /// <summary>Each period's latest result under its own key: a period answered late never replaces the selected one's.</summary>
    private readonly Dictionary<UsageReadKey, (UsageRead Read, UsageData Data)> results = [];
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
    private (UsageRead Read, UsageData Data, long FromHour, UsageAmount Total)? trayCache;

    // The backend starts with days=1. Count its buckets against local midnight
    // for the tray; only a matching panel query may populate the panel's cache.
    private UsageAmount UnfilteredTotal(UsageData data, UsageRange range) =>
        new UsageDisplaySnapshot(DisplayMapping.Buckets(data), range, Now, Zone).Total;

    public string TrayTooltip()
    {
        if (!IsConfigured || waitingForStartupUsage || Settings is not { } settings) return "Vibe Usage";
        var parts = new List<string> { "Vibe Usage" };
        var key = KeyFor(Panel.Range, Now);
        UsageAmount? total = null;
        if (accountChecks == 0 && (settings.ShowCostInTray || settings.ShowTokensInTray))
        {
            if (results.TryGetValue(key, out var current))
            {
                // With the panel hidden, 24H rolls by the hour and 7D/30D/90D by local day.
                long fromHour = current.Read.Range.Bounds(Now, Zone).Start.ToUnixTimeSeconds() / 3600;
                if (trayCache is not { } cache || cache.Read != current.Read || cache.Data != current.Data || cache.FromHour != fromHour)
                    trayCache = (current.Read, current.Data, fromHour, UnfilteredTotal(current.Data, current.Read.Range));
                total = trayCache.Value.Total;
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

    /// <summary>Active time for a period and the effective filters; none until the backend can read it (demo only).</summary>
    public Func<UsageRange, UsageFilters, ActivityState>? ActivitySource { get; set; }

    /// <summary>The backend query of the selected period.</summary>
    public UsageQuery SelectionQuery => UsageQueries.For(Panel.Range, Now, Zone);

    private UsageReadKey KeyFor(UsageRange range, DateTimeOffset now) => UsageReadKey.For(accountGeneration, range, now, Zone);

    private UsageRead SelectionRead() => new(SelectionQuery, Panel.Range, KeyFor(Panel.Range, Now));

    /// <summary>The local day, as the read keys count it.</summary>
    private DateOnly Today(DateTimeOffset? at = null) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at ?? Now, Zone).DateTime);

    /// <summary>The selected period is being read.</summary>
    public bool UsageReadPending => pendingRead?.Key == KeyFor(Panel.Range, Now);

    /// <summary>The server's names for tools and models of the shown usage.</summary>
    public UsageNames? UsageNames => DisplayMapping.Names(Shown?.Data.Names);

    /// <summary>The shown usage's buckets (the filter menu lists its terminals, tools and models).</summary>
    public IReadOnlyList<UsageBucket> LoadedBuckets => Shown is { } l ? DisplayMapping.Buckets(l.Data) : [];

    /// <summary>The selected period's result, else the one drawn before it (never another day's 今天 or 24H).</summary>
    private (UsageRead Read, UsageData Data)? Shown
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
        LoadedUsage? loaded = results.TryGetValue(key, out var r) ? new(key, Snapshot(r.Data, r.Read.Range, now)) : null;
        return keeper.Resolve(key, loaded, pendingRead?.Key == key, finishedReads.Contains(key), now, Zone);
    }

    private UsageDisplaySnapshot Snapshot(UsageData data, UsageRange range, DateTimeOffset now) =>
        new(DisplayMapping.Buckets(data), range, now, Zone, Panel.EffectiveFilters(Enabled), DisplayMapping.Names(data.Names));

    /// <summary>Active time for the period of the last figures read (what a faded card still shows).</summary>
    public ActivityState ActivityForShown() => Shown is { } l
        ? ActivitySource?.Invoke(l.Read.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false)
        : Activity();

    /// <summary>Active time for the selected period and effective filters.</summary>
    public ActivityState Activity() =>
        ActivitySource?.Invoke(Panel.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false);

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
            trayCache = null;
            todayTray = null;
            shownKey = null;
            pendingRead = null;
            finishedReads.Clear();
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
        waitingForStartupUsage = false;
        var read = pendingRead is { } p && p.Query == snapshot.Query ? p : snapshot.Query == SelectionQuery ? SelectionRead() : null;
        if (read != null) Accept(read, snapshot.Data);
        else if (Panel.Range.Period == Period.Today && CoversToday(snapshot.Query))
            todayTray = (KeyFor(UsageRange.Today, Now), UnfilteredTotal(snapshot.Data, UsageRange.Today));
    }

    // Startup reads days=1. After midnight with the panel hidden, a successful
    // sync can still refresh the last open's query from yesterday's midnight.
    private bool CoversToday(UsageQuery query) => query is UsageQuery.Days { Count: 1 }
        || query is UsageQuery.From from && DateTimeOffset.TryParse(from.FromIso, out var start)
            && start <= UsageRange.Today.Bounds(Now, Zone).Start;

    private void Accept(UsageRead read, UsageData data)
    {
        if (read.Key.AccountGeneration != accountGeneration) return;
        waitingForStartupUsage = false;
        var today = Today();
        foreach (var old in results.Keys.Where(k => k.LocalDay is { } d && d != today).ToArray()) results.Remove(old);
        results[read.Key] = (read, data);
        finishedReads.Add(read.Key);
        if (read.Key == KeyFor(Panel.Range, Now)) shownKey = read.Key;
        if (pendingRead?.Key == read.Key) pendingRead = null;
    }

    /// <summary>A read ended without figures (its error event, or the command failed). Earlier figures of the period stay.</summary>
    private void UsageReadFailed(UsageQuery query)
    {
        var read = pendingRead is { } p && p.Query == query ? p : query == SelectionQuery ? SelectionRead() : null;
        if (read != null) Fail(read);
    }

    private void Fail(UsageRead read)
    {
        if (read.Key.AccountGeneration != accountGeneration) return;
        finishedReads.Add(read.Key);
        if (pendingRead?.Key == read.Key) pendingRead = null;
    }

    /// <summary>
    /// On a real open: check the account (local), then tell the backend
    /// with <c>panel_opened</c> — the open's only usage read. It refreshes
    /// the selected period and the quotas, and its answer comes as an event
    /// (figures or an error). A result under a minute old it reuses without
    /// an event; that one is the backend's local copy (<c>cached_usage</c>),
    /// taken once the command has returned if the period is still unanswered.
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
        readDay = Today();
        var read = SelectionRead();
        bool have = results.ContainsKey(read.Key);
        bool waits = IsConfigured && !have;
        if (have) shownKey = read.Key;
        if (waits) pendingRead = read;
        Changed?.Invoke();
        try
        {
            await backend.PanelOpenedAsync(read.Query);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"panel_opened failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
            if (waits) Set(() => Fail(read));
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

    /// <summary>
    /// The panel's 30-second clock while it is up: on a new local day, the
    /// selected period is read again, once (Mac <c>calendarDayDidChange</c>
    /// with the panel visible). 今天 and 24H then count for the new day.
    /// </summary>
    public void PanelClockTick()
    {
        var today = Today();
        if (readDay is not { } day || day == today) return;
        readDay = today;
        if (!IsConfigured) return;
        ShellLog.Write("usage: new day, reading the period again");
        var read = SelectionRead();
        if (!results.ContainsKey(read.Key)) pendingRead = read;
        ReadUsage(read);
    }

    /// <summary>Reads a period unless the same period is already being read (a quick 7D → 30D → 7D sends 7D once).</summary>
    private async void ReadUsage(UsageRead read)
    {
        if (!inFlight.Add(read.Key)) return;
        try
        {
            var data = await backend.FetchUsageAsync(read.Query);
            Set(() => Accept(read, data));
        }
        catch (Exception ex)
        {
            ShellLog.Write($"fetch_usage failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
            Set(() => Fail(read));
        }
        finally
        {
            inFlight.Remove(read.Key);
        }
    }

    // -- actions --------------------------------------------------------------------------

    /// <summary>A period from the title row or the time menu: read it (the backend reuses a fresh result).</summary>
    public void SelectPeriod(UsageRange range)
    {
        if (range == Panel.Range) return;
        Panel.Range = range;
        ShellLog.Write($"usage period {range.Label}{(range.Period == Period.Custom ? " " + range.ChipLabel : "")}");
        var read = SelectionRead();
        // A result of this period already here shows at once (Mac paints the cached answer with the selection) while it is read again.
        if (results.ContainsKey(read.Key)) shownKey = read.Key;
        else pendingRead = read;
        Changed?.Invoke();
        ReadUsage(read);
    }

    public void SetFilters(UsageFilters filters)
    {
        Panel.Filters = filters;
        ShellLog.Write($"usage filters terminal={filters.Hostnames.Count} tool={filters.Sources.Count} model={filters.Models.Count}");
        Changed?.Invoke();
    }

    public void SetHero(Hero hero)
    {
        if (Panel.Hero == hero) return;
        Panel.Hero = hero;
        ShellLog.Write($"usage hero {hero}");
        Changed?.Invoke();
    }

    public void ToggleHeroUnit()
    {
        Panel.ToggleHeroUnit();
        ShellLog.Write($"usage unit cny={Panel.UsesCny} chineseTokens={Panel.UsesChineseTokens}");
        Changed?.Invoke();
    }

    public void SetMetric(Dimension card, Metric metric)
    {
        if (Panel[card] == metric) return;
        Panel[card] = metric;
        ShellLog.Write($"details {card} by {metric}");
        Changed?.Invoke();
    }
}
