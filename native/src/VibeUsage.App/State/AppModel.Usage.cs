using System;
using System.Collections.Generic;
using System.Linq;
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
    private readonly UsageFiguresKeeper keeper = new();
    private readonly HashSet<UsageQuery> finishedReads = [];
    private (UsageQuery Query, UsageRange Range)? pendingRead;
    private (UsageQuery Query, UsageRange Range, UsageData Data)? loadedUsage;
    private readonly long accountGeneration = 0;

    /// <summary>The clock the panel reads. The demo fixes it (today 15:42), as the Mac renders do.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    public DateTimeOffset Now => Clock();

    public TimeZoneInfo Zone => TimeZoneInfo.Local;

    /// <summary>Active time for a period and the effective filters; none until the backend can read it (demo only).</summary>
    public Func<UsageRange, UsageFilters, ActivityState>? ActivitySource { get; set; }

    /// <summary>The backend query of the selected period.</summary>
    public UsageQuery SelectionQuery => UsageQueries.For(Panel.Range, Now, Zone);

    /// <summary>The selected period is being read.</summary>
    public bool UsageReadPending => pendingRead?.Query == SelectionQuery;

    /// <summary>The server's names for tools and models of the loaded usage.</summary>
    public UsageNames? UsageNames => DisplayMapping.Names(loadedUsage?.Data.Names);

    /// <summary>The loaded usage's buckets (the filter menu lists its terminals, tools and models).</summary>
    public IReadOnlyList<UsageBucket> LoadedBuckets => loadedUsage is { } l ? DisplayMapping.Buckets(l.Data) : [];

    /// <summary>What the usage cards show (loading blocks, figures, faded figures or 「—」), with the effective filters.</summary>
    public UsageFigures Figures(DateTimeOffset now)
    {
        var key = UsageReadKey.For(accountGeneration, Panel.Range, now, Zone);
        LoadedUsage? loaded = loadedUsage is { } l
            ? new(UsageReadKey.For(accountGeneration, l.Range, now, Zone), Snapshot(l.Data, l.Range, now))
            : null;
        return keeper.Resolve(key, loaded, UsageReadPending, finishedReads.Contains(SelectionQuery), now, Zone);
    }

    private UsageDisplaySnapshot Snapshot(UsageData data, UsageRange range, DateTimeOffset now) =>
        new(DisplayMapping.Buckets(data), range, now, Zone, Panel.EffectiveFilters(Enabled), DisplayMapping.Names(data.Names));

    /// <summary>Active time for the period of the last figures read (what a faded card still shows).</summary>
    public ActivityState ActivityForShown() => loadedUsage is { } l
        ? ActivitySource?.Invoke(l.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false)
        : Activity();

    /// <summary>Active time for the selected period and effective filters.</summary>
    public ActivityState Activity() =>
        ActivitySource?.Invoke(Panel.Range, Panel.EffectiveFilters(Enabled)) ?? new ActivityState(null, false);

    // -- reads ----------------------------------------------------------------------------

    /// <summary>A usage result from the backend (its event, the start-up cache, or a read's answer).</summary>
    private void ReceiveUsage(UsageSnapshot? snapshot)
    {
        if (snapshot == null) return;
        var query = snapshot.Query;
        UsageRange? range = pendingRead is { } p && p.Query == query ? p.Range : query == SelectionQuery ? Panel.Range : null;
        if (range == null) return;
        loadedUsage = (query, range, snapshot.Data);
        finishedReads.Add(query);
        if (pendingRead?.Query == query) pendingRead = null;
    }

    /// <summary>A read ended without figures (its error event, or the command failed).</summary>
    private void UsageReadFailed(UsageQuery query)
    {
        if (pendingRead?.Query != query && query != SelectionQuery) return;
        finishedReads.Add(query);
        if (pendingRead?.Query == query) pendingRead = null;
    }

    /// <summary>On a real open: read the selected period unless its figures are already here.</summary>
    private void ReadOnOpen()
    {
        var query = SelectionQuery;
        if (loadedUsage?.Query != query) pendingRead = (query, Panel.Range);
        Run(() => backend.PanelOpenedAsync(query), "panel_opened");
    }

    // -- actions --------------------------------------------------------------------------

    /// <summary>A period from the title row or the time menu: read it (the backend reuses a fresh result).</summary>
    public void SelectPeriod(UsageRange range)
    {
        if (range == Panel.Range) return;
        Panel.Range = range;
        ShellLog.Write($"usage period {range.Label}{(range.Period == Period.Custom ? " " + range.ChipLabel : "")}");
        var query = SelectionQuery;
        pendingRead = (query, range);
        Changed?.Invoke();
        ReadUsage(query, range);
    }

    private async void ReadUsage(UsageQuery query, UsageRange range)
    {
        try
        {
            var data = await backend.FetchUsageAsync(query);
            Set(() => ReceiveUsage(new UsageSnapshot(query, data)));
        }
        catch (Exception ex)
        {
            ShellLog.Write($"fetch_usage failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
            Set(() => UsageReadFailed(query));
        }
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
