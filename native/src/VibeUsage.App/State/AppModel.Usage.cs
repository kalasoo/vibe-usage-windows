using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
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
/// when the panel opens (<c>panel_opened</c>), a period the user picks
/// (<c>fetch_usage</c>, as the Tauri panel does). The backend keeps the
/// period and reuses a result under a minute old. Prefetching other periods,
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
    private (UsageRead Read, UsageData Data)? loadedUsage;
    private long accountGeneration;
    private (bool Linked, string Server, string? Key)? account;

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

    /// <summary>The selected period is being read.</summary>
    public bool UsageReadPending => pendingRead?.Key == KeyFor(Panel.Range, Now);

    /// <summary>The server's names for tools and models of the loaded usage.</summary>
    public UsageNames? UsageNames => DisplayMapping.Names(loadedUsage?.Data.Names);

    /// <summary>The loaded usage's buckets (the filter menu lists its terminals, tools and models).</summary>
    public IReadOnlyList<UsageBucket> LoadedBuckets => loadedUsage is { } l ? DisplayMapping.Buckets(l.Data) : [];

    /// <summary>
    /// What the usage cards show (loading blocks, figures, faded figures or
    /// 「—」), with the effective filters. The loaded figures keep the key of
    /// their read, so yesterday's 今天 or 24H never pass for today's (Mac
    /// <c>loadedRange(at:)</c>), nor another account's.
    /// </summary>
    public UsageFigures Figures(DateTimeOffset now)
    {
        var key = KeyFor(Panel.Range, now);
        LoadedUsage? loaded = loadedUsage is { } l ? new(l.Read.Key, Snapshot(l.Data, l.Read.Range, now)) : null;
        return keeper.Resolve(key, loaded, pendingRead?.Key == key, finishedReads.Contains(key), now, Zone);
    }

    private UsageDisplaySnapshot Snapshot(UsageData data, UsageRange range, DateTimeOffset now) =>
        new(DisplayMapping.Buckets(data), range, now, Zone, Panel.EffectiveFilters(Enabled), DisplayMapping.Names(data.Names));

    /// <summary>Active time for the period of the last figures read (what a faded card still shows).</summary>
    public ActivityState ActivityForShown() => loadedUsage is { } l
        ? ActivitySource?.Invoke(l.Read.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false)
        : Activity();

    /// <summary>Active time for the selected period and effective filters.</summary>
    public ActivityState Activity() =>
        ActivitySource?.Invoke(Panel.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false);

    // -- account ------------------------------------------------------------------------------

    /// <summary>
    /// The linked account and server as the backend reports them (a local
    /// read). A change — another key or server through the shared config, an
    /// unlink — drops every result of the previous account: shown, kept,
    /// pending and on its way.
    /// </summary>
    private void ApplyStatus(AppStatus status)
    {
        Status = status;
        var next = (status.Configured, status.ApiUrl, status.ApiKeyDisplay);
        if (account is { } previous && previous != next)
        {
            accountGeneration++;
            loadedUsage = null;
            pendingRead = null;
            finishedReads.Clear();
            ShellLog.Write("usage: account or server changed, figures dropped");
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
        var read = pendingRead is { } p && p.Query == snapshot.Query ? p : snapshot.Query == SelectionQuery ? SelectionRead() : null;
        if (read != null) Accept(read, snapshot.Data);
    }

    private void Accept(UsageRead read, UsageData data)
    {
        if (read.Key.AccountGeneration != accountGeneration) return;
        loadedUsage = (read, data);
        finishedReads.Add(read.Key);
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
    /// On a real open: tell the backend (it refreshes the selected period and
    /// the quotas), and unless the period's figures are already here, wait on
    /// a read of it. The two never make two requests: the backend reads one
    /// at a time and answers the second from the first (a result under a minute old).
    /// </summary>
    private async void ReadOnOpen()
    {
        await RefreshAccountAsync();
        var read = SelectionRead();
        Run(() => backend.PanelOpenedAsync(read.Query), "panel_opened");
        if (loadedUsage?.Read.Key == read.Key) return;
        pendingRead = read;
        Changed?.Invoke();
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
        if (loadedUsage?.Read.Key != read.Key) pendingRead = read;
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
