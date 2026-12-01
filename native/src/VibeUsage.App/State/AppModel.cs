using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.Backend;
using VibeUsage.Display;
using DisplayProvider = VibeUsage.Display.Provider;

namespace VibeUsage.App.State;

/// <summary>
/// The shell's one application state (Mac <c>AppState</c>), shared by the
/// panel and later the settings window. Backend events arrive on the UI
/// thread; every subscription reads the current value after subscribing and
/// drops it when a newer event already arrived (<see cref="BackendWatches"/>).
/// The panel's navigation lives in <see cref="Panel"/>, not in the view, so
/// hiding the window keeps it and a real open resets it.
/// </summary>
internal sealed partial class AppModel : IDisposable
{
    private readonly IBackend backend;
    private readonly List<IDisposable> watches = [];
    private bool disposed;

    public AppStatus? Status { get; private set; }
    public AppSettings? Settings { get; private set; }
    public QuotaCache? Quotas { get; private set; }
    /// <summary>Products the backend found installed (「未检测到安装」 vs 「没读到额度，原因未知」); null until read.</summary>
    public IReadOnlySet<DisplayProvider>? Detected { get; private set; }
    public SyncState Sync { get; private set; } = new("idle");
    public UsagePanelState Panel { get; } = new();
    public long UsageAccountGeneration => accountGeneration;

    /// <summary>Something the panel draws changed.</summary>
    public event Action? Changed;
    public event Action<bool>? PanelChanged;

    private void NotifyChanged(bool usageOnly = false)
    {
        PanelChanged?.Invoke(usageOnly);
        Changed?.Invoke();
    }

    /// <summary>The backend asked the host to quit (an update is being installed).</summary>
    public event Action? ExitRequested;

    public StylePreference Style { get; }
    public bool Classic => Style.Style == InterfaceStyle.Classic;
    public ClassicFilters ClassicFilters { get; } = new();
    public QuotaProduct[] Products { get; private set; } = [];

    public AppModel(IBackend backend, bool autostart = false, StylePreference? style = null)
    {
        this.backend = backend;
        Style = style ?? new();
        if (Classic) Panel.Range = new(Period.RollingDay);
        waitingForStartupUsage = autostart;
        // The demo clock and report are fixed for reproducible screenshots.
        if (DemoBackend.Find(backend) is { } demo)
        {
            Demo = demo;
            Clock = () => demo.Now;
            ActivitySource = demo.Activity;
        }
    }

    /// <summary>The fake backend's demo, for the CI scenes; null on the real backend.</summary>
    public DemoData? Demo { get; }

    public bool IsConfigured => Status?.Configured == true;

    public async Task StartAsync()
    {
        watches.Add(backend.Subscribe(e =>
        {
            if (e is BackendEvent.ExitRequested) ExitRequested?.Invoke();
            if (e is BackendEvent.ShortcutReady shortcut) ReceiveShortcut(shortcut.Value);
            if (e is BackendEvent.ActivityChanged(var activity) && ReadForEvent(activity.Query, activity.Context) is { } read
                && ReceiveActivity(activity, read)) NotifyChanged(usageOnly: true);
            // The reason can name the server; the log keeps only that a read failed.
            if (e is BackendEvent.UsageFailed(var failed) && ReadForEvent(failed.Query, failed.Context) is { } failedRead)
            {
                ShellLog.Write("usage: read failed");
                Set(() => { waitingForStartupUsage = false; Fail(failedRead, failed.Error); }, usageOnly: true);
            }
        }));
        watches.Add(await backend.WatchQuotasAsync(q => Set(() => { Quotas = q; LogQuotas(q); })));
        watches.Add(await backend.WatchAsync(backend.GetSyncStateAsync,
            e => e is BackendEvent.SyncChanged s ? (true, s.Value) : (false, Sync), s => Set(() =>
            {
                Sync = s;
                if (s.Status is "success" or "error") waitingForStartupUsage = false;
                LogSync(s);
            })));
        watches.Add(await backend.WatchAsync<AppSettings?>(async () => await backend.GetSettingsAsync(),
            e => e is BackendEvent.SettingsChanged s ? (true, s.Value) : (false, null),
            s => Set(() =>
            {
                if (Settings == null && s != null)
                    Panel.Hero = DisplayMapping.Hero(s.RecentUsageMetric);
                if (Settings != null && s != null && Settings.UpdateChannel != s.UpdateChannel)
                {
                    updateChannelRevision++;
                    switchedBackToStable = s.UpdateChannel == UpdateChannel.Stable;
                    CheckingUpdate = false;
                    UpdateCheckMessage = null;
                }
                Settings = s;
                UpdateActivityFilters();
            })));
        watches.Add(await backend.WatchAsync(backend.CachedUsageAsync,
            e => e is BackendEvent.UsageChanged u ? (true, u.Value) : (false, null), u => Set(() => { ReceiveUsage(u); LogUsage(u); }, usageOnly: true)));
        ApplyStatus(await backend.GetAppStatusAsync());
        ShellLog.Write($"status: linked={Status!.Configured}");
        NotifyChanged();
        ReadDetected();
        watches.Add(await backend.WatchUpdatesAsync(u => Set(() => ReceiveOffer(u))));
    }

    /// <summary>The local product catalogue (no network): which products are installed.</summary>
    private async void ReadDetected()
    {
        try
        {
            var products = await backend.GetQuotaProductsAsync();
            UpdateDetected(products);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"get_quota_products failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
        }
    }

    // One line per change of what the backend reports, for testers and CI.
    // Kinds and codes only: no tokens, keys, server addresses or numbers.
    private string? lastQuotaLine, lastSyncLine;

    private void LogQuotas(QuotaCache cache)
    {
        var parts = cache.Snapshots.Select(q =>
            $"{q.Provider}={q.Status.Kind}{(q.LiveFailure is { } f ? "/" + f.Code : "")}{(q.EmptyReason is { } r ? "/" + r : "")}");
        var line = $"quotas: refreshing={cache.Refreshing} scope={cache.Scope?.ToString() ?? "all"} {string.Join(" ", parts)}";
        if (line == lastQuotaLine) return;
        lastQuotaLine = line;
        ShellLog.Write(line);
    }

    private void LogSync(SyncState state)
    {
        var line = $"sync: {state.Status}";
        if (line == lastSyncLine) return;
        lastSyncLine = line;
        ShellLog.Write(line);
    }

    private static void LogUsage(UsageSnapshot? snapshot)
    {
        if (snapshot != null) ShellLog.Write($"usage: {snapshot.Data.Buckets.Length} buckets ({snapshot.Query.GetType().Name})");
    }

    private void Set(Action change, bool usageOnly = false)
    {
        if (disposed) return;
        change();
        NotifyChanged(usageOnly);
    }

    // -- what the panel draws ---------------------------------------------------------------

    /// <summary>Enabled subscriptions in the user's order (Mac <c>quotaCardProviders</c>).</summary>
    public IReadOnlyList<DisplayProvider> Enabled
    {
        get
        {
            if (Settings is not { } s) return [];
            var order = s.QuotaProductOrder.ToList();
            return s.SelectedQuotaProductIds
                .OrderBy(p => order.IndexOf(p) is int i && i >= 0 ? i : int.MaxValue)
                .Select(DisplayMapping.Provider)
                .ToArray();
        }
    }

    public Display.QuotaDisplayMode QuotaMode => Settings?.QuotaDisplayMode == VibeUsage.Backend.QuotaDisplayMode.Remaining
        ? Display.QuotaDisplayMode.Remaining : Display.QuotaDisplayMode.Used;

    public QuotaPanelDisplay QuotaDisplay(DateTimeOffset now)
    {
        var snapshots = Quotas?.Snapshots.Select(DisplayMapping.Quota).ToArray() ?? [];
        var refreshing = QuotaRefresh.Reading(Quotas, Enabled.Select(DisplayMapping.Backend).ToArray())?
            .Select(DisplayMapping.Provider).ToHashSet();
        var region = Settings is { } s ? DisplayMapping.Region(s.ZCodeQuotaRegion) : VibeUsage.Display.ZCodeRegion.BigModel;
        return new QuotaPanelDisplay(snapshots, Enabled, Panel.SelectedSubscription, now, refreshing, Detected, region, QuotaMode);
    }

    public DateTimeOffset? LastSuccessfulSync =>
        (Sync.LastSyncAt ?? Settings?.LastSuccessfulSyncAt) is ulong ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;

    // -- actions -----------------------------------------------------------------------------

    /// <summary>
    /// A real open of the panel: back to 概览 and collapsed (Mac
    /// <c>panelWillOpen</c>), then tell the backend, which reads the selected
    /// period (kept for the session, 今天 at first).
    /// </summary>
    public void PanelOpening()
    {
        Panel.PanelDidOpen();
        ReadOnOpen();
    }

    public void Select(DisplayProvider? provider)
    {
        Panel.SelectedSubscription = provider;
        UpdateActivityFilters();
        NotifyChanged();
    }

    public void ToggleDetails()
    {
        Panel.DetailsExpanded = !Panel.DetailsExpanded;
        ShellLog.Write($"details {(Panel.DetailsExpanded ? "expanded" : "collapsed")}");
        NotifyChanged();
    }

    /// <summary>A quota read is in flight (any subscription, or the start-up wait): 「刷新额度」 and 「重试」 wait.</summary>
    public bool QuotasBusy => QuotaRefresh.Busy(Quotas);

    /// <summary>The overview refreshes all enabled quotas. Detail and retry refresh that provider.</summary>
    public void RefreshQuotas(DisplayProvider? onScreen)
    {
        if (QuotasBusy)
        {
            ShellLog.Write("quota refresh ignored: a read is in flight");
            return;
        }
        ShellLog.Write($"quota refresh requested scope={(onScreen?.ToString() ?? "all")}");
        if (onScreen is { } provider)
            Run(() => backend.RefreshQuotaAsync(DisplayMapping.Backend(provider)), "refresh_quota");
        else
            Run(() => backend.GetRateLimitsAsync(force: true), "get_rate_limits");
    }

    /// <summary>
    /// Dragging a round button: <paramref name="provider"/> goes before
    /// <paramref name="before"/>, or after the last enabled subscription when
    /// null (Mac <c>moveQuotaProduct</c>), in the order Settings stores.
    /// </summary>
    public void MoveSubscription(DisplayProvider provider, DisplayProvider? before)
    {
        if (Settings is not { } s) return;
        var order = SubscriptionOrder.Move(s.QuotaProductOrder, Enabled.Select(DisplayMapping.Backend).ToArray(),
            DisplayMapping.Backend(provider), before is { } b ? DisplayMapping.Backend(b) : null);
        if (order == null) return;
        ShellLog.Write("reorder quota cards");
        Run(() => backend.UpdateSettingAsync(SettingChange.QuotaProductOrder(order)), "update_setting");
    }

    public void TriggerSync()
    {
        ShellLog.Write("sync requested");
        Run(backend.TriggerSyncAsync, "trigger_sync");
    }

    /// <summary>「网页版」「排行榜」: the backend checks the address and hands it to the default browser.</summary>
    public void OpenWeb(string path)
    {
        if (Status?.ApiUrl is not { Length: > 0 } server) return;
        ShellLog.Write($"open web {path}");
        Run(() => backend.OpenExternalAsync(server.TrimEnd('/') + "/" + path), "open_external");
    }

    /// <summary>The backend, for the settings window's own reads and actions.</summary>
    public IBackend Backend => backend;

    /// <summary>The account line again (local <c>get_app_status</c>): after the settings window opens, a re-link or a reset.</summary>
    public async Task ReloadStatusAsync()
    {
        await RefreshAccountAsync();
        NotifyChanged();
    }

    /// <summary>「重新检测」 in Settings found the products again: the panel's 「未检测到安装」 follows.</summary>
    public void UpdateDetected(IEnumerable<QuotaProduct> products) =>
        Set(() =>
        {
            Products = products.ToArray();
            Detected = Products.Where(p => p.IsDetected).Select(p => DisplayMapping.Provider(p.Provider)).ToHashSet();
        });

    public void ChangeStyle(Action<StylePreference> change)
    {
        var previous = Style.Style;
        change(Style);
        if (previous != Style.Style)
        {
            Panel.PanelDidOpen();
            // Carry the manual selections shared by both panels. Project is classic-only.
            if (Classic)
            {
                CopyToClassic(ClassicDimension.Tool, Panel.Filters.Sources);
                CopyToClassic(ClassicDimension.Model, Panel.Filters.Models);
                CopyToClassic(ClassicDimension.Terminal, Panel.Filters.Hostnames);
            }
            else
            {
                Panel.Filters = new(ClassicFilters[ClassicDimension.Tool], ClassicFilters[ClassicDimension.Model],
                    ClassicFilters[ClassicDimension.Terminal]);
            }
            Panel.Range = Classic ? new(Period.RollingDay) : UsageRange.Today;
            shownKey = null;
            pendingRead = null;
            requestedActivity = pendingActivity = null;
            var read = SelectionRead();
            if (IsConfigured && !results.ContainsKey(read.Key)) pendingRead = read;
            // Rust also remembers the skin and query when signed out, for the first sync after linking.
            ReadUsage(read);
        }
        NotifyChanged();

        void CopyToClassic(ClassicDimension dimension, IReadOnlySet<string> selections)
        {
            var target = ClassicFilters[dimension];
            target.Clear();
            target.UnionWith(selections);
        }
    }

    public string? ClassicQuotaError { get; private set; }
    public async void SaveClassicQuotaView(SettingChange change)
    {
        try
        {
            await backend.UpdateSettingAsync(change);
            if (ClassicQuotaError != null) Set(() => ClassicQuotaError = null);
        }
        catch (Exception ex)
        {
            var error = ActionError(ex);
            if (ClassicQuotaError != error) Set(() => ClassicQuotaError = error);
        }
    }

    private static async void Run(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            // Codes only: backend messages are for the UI and may name local paths.
            ShellLog.Write($"{what} failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");
        }
    }

    /// <summary>Closes the backend: it stops accepting commands, ends its child processes (up to ~5 s) and returns.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        linkAttempt?.Dispose();
        foreach (var w in watches) w.Dispose();
        watches.Clear();
        backend.Dispose();
    }
}
