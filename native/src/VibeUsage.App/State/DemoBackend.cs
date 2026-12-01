using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.Backend;

namespace VibeUsage.App.State;

/// <summary>
/// The in-memory fake backend with made-up data: the quota readings of the
/// Mac panel renderer's scene (<see cref="DemoScenes"/>; 131a by default:
/// Claude, Codex, Cursor, Grok) and today's usage ($41.20 and 65.5M).
/// 「刷新额度」 pretends to read for a moment; dragging a round button saves
/// the order in memory. Nothing here touches the network, the disk or
/// credentials. Until the vertical slice (#94) wires
/// <see cref="NativeBackend"/>, the shell always runs on this; afterwards CI
/// screenshots keep using it.
/// </summary>
internal static class DemoBackend
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FakeBackend, DemoData> Running = new();

    public static FakeBackend Create(DemoScenario scenario, SynchronizationContext context, DemoSettingsScene? settings = null)
    {
        var fake = new FakeBackend(context);
        var data = new DemoData(scenario, DemoUsage.FixedNow(TimeZoneInfo.Local), settings);
        fake.Respond = (name, args) => data.AnswerAsync(fake, name, args);
        Running.AddOrUpdate(fake, data);
        return fake;
    }

    /// <summary>The demo behind a fake backend, with a fixed clock and activity.</summary>
    public static DemoData? Find(IBackend backend) => backend is FakeBackend fake && Running.TryGetValue(fake, out var data) ? data : null;
}

/// <summary>Answers for the commands the shell sends; the rest fall back to the shared contract samples.</summary>
internal sealed class DemoData
{
    private readonly DemoScene scene;
    private readonly DateTimeOffset now;
    private readonly DemoReadings readings;
    private readonly object gate = new();
    private DateTimeOffset lastSync;
    private string[] order;
    private string[] selected;
    private string[]? readingProviders;
    private string? refreshScope;

    // -- the settings window's state (made up, in memory) -------------------------------------
    private readonly DemoSettingsScene? settingsScene;
    private bool linked;
    private bool showCost = true, showTokens;
    private string recentUsageMetric = "cost";
    private string updateChannel = "stable";
    private string quotaDisplayMode;
    private bool autoCheckUpdates = true, hasUpdate;
    private string region = "bigModel", egress = "auto";
    private bool bigModelKey, zAiKey;
    private bool launchAtLogin;
    private string cursorState;
    private string? cursorEmail, cursorError;
    private readonly Dictionary<string, List<string>> roots = [];
    private JsonArray history;
    private string syncStatus;
    private string? syncMessage;

    public const double TotalCost = 41.20;
    public const long TotalTokens = 65_500_000;

    private readonly DemoUsage usage;
    private readonly JsonObject? classicFixture;
    private string? selectedTab;
    private UsageQuery? firstUsageRead;
    private JsonElement? cachedUsage;
    private int linkStarts, installStarts;
    private readonly TaskCompletionSource<JsonElement> delayedCode = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DemoData(DemoScenario scenario, DateTimeOffset now, DemoSettingsScene? settings = null)
    {
        scene = DemoScenes.For(scenario);
        quotaDisplayMode = scene.QuotaDisplayMode;
        hasUpdate = scene.Id == "136b";
        if (scenario.Id == "classic")
        {
            using var stream = typeof(DemoData).Assembly.GetManifestResourceStream("classic-fixture.json")!;
            classicFixture = JsonNode.Parse(stream)!.AsObject();
            now = DateTimeOffset.Parse((string)classicFixture["now"]!, CultureInfo.InvariantCulture);
        }
        this.now = now;
        readings = new DemoReadings(now);
        usage = new DemoUsage(scene, now, TimeZoneInfo.Local);
        lastSync = now.AddMinutes(-26);
        settingsScene = settings;
        selected = settings?.Selected ?? scene.Subscriptions;
        order = settings?.Order ?? scene.Subscriptions;
        if (classicFixture != null)
            order = selected = classicFixture["get_rate_limits"]!.AsArray().Select(q => (string)q!["provider"]!).ToArray();
        linked = settings?.Linked ?? (scene.Id != "136j");
        if (linked && !scene.StartupWait && !scene.UsageHangs && !scene.UsageFails)
            cachedUsage = Element(new JsonObject { ["query"] = new JsonObject { ["kind"] = "days", ["days"] = 1 },
                ["data"] = UsageResponse(new UsageQuery.Days(1)) });
        bigModelKey = settings?.ZCodeKey ?? false;
        cursorState = settings?.Cursor ?? "signedOut";
        cursorEmail = cursorState is "signedIn" or "expired" ? "name@example.com" : null;
        cursorError = settings?.CursorError;
        foreach (var (source, paths) in settings?.Roots ?? []) roots[source] = [.. paths];
        history = DemoSettings.History(now, settings?.Failures ?? 0);
        syncStatus = settings?.SyncStatus ?? "idle";
        syncMessage = settings?.SyncMessage;
    }

    public DemoScene Scene => scene;

    /// <summary>The settings window's scene, when the app was started on one (CI).</summary>
    public DemoSettingsScene? SettingsScene => settingsScene;

    /// <summary>The demo's clock: today 15:42, as the Mac renders.</summary>
    public DateTimeOffset Now => now;

    public DemoUsage Usage => usage;

    public ActivityState Activity(VibeUsage.Display.UsageRange range, VibeUsage.Display.UsageFilters effective) =>
        usage.Activity(range, effective);

    /// <summary>
    /// Usage reads: answered at once with the scene's figures, unless the
    /// scene holds them (134q: never; 134r: the period picked after the first
    /// read) or fails them.
    /// </summary>
    public Task<JsonElement> AnswerAsync(FakeBackend fake, string name, JsonElement args)
    {
        if (name == "start_device_link" && scene.Id == "136j")
        {
            switch (++linkStarts)
            {
                case 1: return delayedCode.Task;
                case 2:
                    delayedCode.SetResult(Element(new JsonObject { ["userCode"] = "OLD-CODE" }));
                    break;
                case 3: fake.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("expired"))); break;
                case 4:
                    linked = true;
                    fake.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("success")));
                    break;
            }
        }
        if (name == "install_update" && scene.Id == "136b")
            return ++installStarts == 1
                ? Task.FromException<JsonElement>(new BackendException(new("backend", "安装包校验失败")))
                : new TaskCompletionSource<JsonElement>().Task;
        if (name is "fetch_usage" or "select_period" or "panel_opened")
        {
            if (!linked) return name == "panel_opened" ? Task.FromResult(Element(null))
                : Task.FromException<JsonElement>(new BackendException(new("backend", "未配置")));
            var query = Typed(new JsonObject { ["query"] = JsonNode.Parse(args.GetProperty("query").GetRawText()), ["data"] = EmptyUsage() },
                b => b.CachedUsageAsync())!.Query;
            firstUsageRead ??= query;
            if (scene.UsageHangs || scene.SwitchTo != null && query != firstUsageRead)
                return new TaskCompletionSource<JsonElement>().Task;
            if (scene.UsageFails)
            {
                if (name != "panel_opened") return Task.FromException<JsonElement>(new BackendException(new("backend", "读取失败")));
                PublishSafe(fake, new BackendEvent.UsageFailed(new UsageError(query, "读取失败")));
                return Task.FromResult(Element(null));
            }
            var data = UsageResponse(query);
            var snapshot = new JsonObject { ["query"] = JsonNode.Parse(args.GetProperty("query").GetRawText()), ["data"] = data };
            cachedUsage = Element(snapshot);
            if (name != "panel_opened") return Task.FromResult(Element(data));
            PublishSafe(fake, new BackendEvent.UsageChanged(Typed(snapshot, b => b.CachedUsageAsync())!));
            return Task.FromResult(Element(null));
        }
        return Task.FromResult(Answer(fake, name, args));
    }

    private static JsonObject EmptyUsage() => new() { ["buckets"] = new JsonArray(), ["hasAnyData"] = false };
    private JsonNode UsageResponse(UsageQuery query) => classicFixture?["fetch_usage"]?.DeepClone() ?? usage.Response(query);

    private static void PublishSafe(FakeBackend fake, BackendEvent e)
    {
        try
        {
            fake.Publish(e);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private string[] Enabled
    {
        get { lock (gate) return selected; }
    }

    public JsonElement Answer(FakeBackend fake, string name, JsonElement args)
    {
        switch (name)
        {
            case "get_app_status":
            {
                var status = new JsonObject
                {
                    ["configured"] = linked,
                    ["hostname"] = "demo",
                    ["apiUrl"] = "https://example.invalid",
                    ["version"] = "0.8.0",
                    ["isDev"] = false,
                    ["runtimeAvailable"] = true,
                    ["testDiagnosticsAvailable"] = settingsScene?.TestBuild ?? false,
#if EXTERNAL_TEST
                    ["updatesAvailable"] = false,
#else
                    ["updatesAvailable"] = true,
#endif
                };
                if (linked) status["apiKeyDisplay"] = "vbu_k3f9...a41c";
                return Element(status);
            }
            case "get_settings":
                return Element(Settings());
            case "get_cached_rate_limits":
                lock (gate)
                {
                    if (readingProviders != null) return Element(Cache(readingProviders, scope: refreshScope));
                    // The start-up wait: refreshing, no providers named yet.
                    return Element(scene.StartupWait ? Cache([], refreshingFlag: true) : Cache(scene.Refreshing));
                }
            case "get_rate_limits":
            case "refresh_quota":
                StartRefresh(fake, name == "refresh_quota" ? args.GetProperty("provider").GetString() : null);
                return Element(Quotas());
            case "get_quota_products":
                return Element(Products());
            case "update_setting":
                return Element(UpdateSetting(fake, args));
            case "cached_usage":
                return linked && cachedUsage is { } snapshot ? snapshot : Element(null);
            case "get_sync_state":
                return Element(SyncState(syncStatus));
            case "get_update_info":
            case "check_for_update":
                if (name == "check_for_update") hasUpdate = scene.Id == "136b";
                if (!hasUpdate) return Element(null);
                var update = new JsonObject { ["version"] = "0.8.1", ["url"] = "https://example.invalid/update" };
                if (name == "check_for_update")
                    fake.Publish(new BackendEvent.UpdateAvailable(Typed(update, b => b.GetUpdateInfoAsync())!));
                return Element(update);
            case "trigger_sync":
                fake.Publish(new BackendEvent.SyncChanged(new SyncState("syncing")));
                _ = FinishSync(fake);
                return Element(null);
            case "settings_shown":
            case "change_filters":
            case "open_external":
            case "cancel_device_link":
            case "install_update":
            case "export_test_diagnostics":
                return Element(null);
            default:
                return SettingsAnswer(fake, name, args) ?? Fixture(name);
        }
    }

    private JsonObject Cache(string[] reading, bool? refreshingFlag = null, string? scope = null) => new()
    {
        ["snapshots"] = Quotas(),
        ["refreshing"] = refreshingFlag ?? reading.Length > 0,
        ["providers"] = Strings(reading),
        ["scope"] = scope,
    };

    private void StartRefresh(FakeBackend fake, string? scope)
    {
        string[] reading;
        lock (gate)
        {
            if (readingProviders != null || (scope != null && !selected.Contains(scope))) return;
            reading = scope == null ? selected : [scope];
            readingProviders = reading;
            refreshScope = scope;
        }
        Publish(fake, Cache(reading, scope: scope));
        _ = FinishRefresh(fake, reading, scope);
    }

    private async Task FinishRefresh(FakeBackend fake, string[] reading, string? scope)
    {
        await Task.Delay(2500).ConfigureAwait(false);
        lock (gate)
        {
            readingProviders = null;
            refreshScope = null;
        }
        Publish(fake, Cache(reading, refreshingFlag: false, scope: scope));
    }

    private static void Publish(FakeBackend fake, JsonObject cache)
    {
        try
        {
            fake.Publish(new BackendEvent.QuotasChanged(Typed(cache, b => b.GetCachedRateLimitsAsync())));
        }
        catch (ObjectDisposedException)
        {
            // The app quit during the pretend read.
        }
    }

    /// <summary>The product catalogue: all eight, detected unless the scene says otherwise.</summary>
    private JsonArray Products()
    {
        if (classicFixture != null) return classicFixture["get_quota_products"]!.DeepClone().AsArray();
        (string Id, string Name)[] catalog =
        [
            ("codex", "Codex"), ("claudeCode", "Claude"), ("cursor", "Cursor"), ("kimi-code", "Kimi Code"),
            ("grok", "Grok"), ("opencode-go", "OpenCode Go"), ("zcode", "ZCode"), ("antigravity", "Antigravity / AGY"),
        ];
        return new JsonArray(catalog.Select(p => (JsonNode)new JsonObject
        {
            ["provider"] = p.Id,
            ["displayName"] = p.Name,
            ["availability"] = "ready",
            ["isDetected"] = !(settingsScene?.NotDetected ?? scene.NotDetected).Contains(p.Id),
        }).ToArray());
    }

    /// <summary>One setting changed (the panel's order, the settings window's switches and menu); kept in memory.</summary>
    private JsonObject UpdateSetting(FakeBackend fake, JsonElement args)
    {
        if (args.TryGetProperty("change", out var change))
        {
            lock (gate)
            {
                if (change.TryGetProperty("quotaProductOrder", out var list))
                    order = list.EnumerateArray().Select(e => e.GetString() ?? "").Where(e => e.Length > 0).ToArray();
                if (change.TryGetProperty("quotaSelectedTabId", out var tab)) selectedTab = tab.GetString();
                if (change.TryGetProperty("quotaDisplayMode", out var display)) quotaDisplayMode = display.GetString()!;
                if (change.TryGetProperty("recentUsageMetric", out var metric)) recentUsageMetric = metric.GetString()!;
                if (change.TryGetProperty("showCostInTray", out var cost)) showCost = cost.GetBoolean();
                if (change.TryGetProperty("showTokensInTray", out var tokens)) showTokens = tokens.GetBoolean();
                if (change.TryGetProperty("egressMode", out var mode)) egress = mode.GetString() ?? "auto";
                if (change.TryGetProperty("autoCheckUpdates", out var enabled)) autoCheckUpdates = enabled.GetBoolean();
                if (change.TryGetProperty("updateChannel", out var channel) && channel.GetString() != updateChannel)
                {
                    updateChannel = channel.GetString()!;
                    hasUpdate = false;
                    fake.Publish(new BackendEvent.UpdateCleared());
                }
            }
        }
        return PublishSettings(fake);
    }

    private JsonObject PublishSettings(FakeBackend fake)
    {
        var settings = Settings();
        try
        {
            fake.Publish(new BackendEvent.SettingsChanged(Typed(settings, b => b.GetSettingsAsync())));
        }
        catch (ObjectDisposedException)
        {
        }
        return settings;
    }

    /// <summary>A command answer as the typed record the events carry, read through the backend library's own contract.</summary>
    private static T Typed<T>(JsonObject json, Func<FakeBackend, Task<T>> read)
    {
        using var parser = new FakeBackend(new SynchronizationContext());
        var element = Element(json);
        parser.Respond = (_, _) => Task.FromResult(element);
        return read(parser).GetAwaiter().GetResult();
    }

    private async Task FinishSync(FakeBackend fake)
    {
        await Task.Delay(1500).ConfigureAwait(false);
        lastSync = now;
        try
        {
            fake.Publish(new BackendEvent.SyncChanged(new SyncState("success", null, (ulong)lastSync.ToUnixTimeMilliseconds())));
        }
        catch (ObjectDisposedException)
        {
            // The app quit during the pretend sync.
        }
    }

    private JsonObject SyncState(string status)
    {
        var state = new JsonObject { ["status"] = status, ["lastSyncAt"] = lastSync.ToUnixTimeMilliseconds() };
        if (status == "error" && syncMessage != null) state["message"] = syncMessage;
        return state;
    }

    private JsonObject Settings()
    {
        lock (gate)
        {
            return new()
            {
                ["showCostInTray"] = showCost,
                ["showTokensInTray"] = showTokens,
                ["codexRateLimitEnabled"] = true,
                ["claudeRateLimitEnabled"] = true,
                ["selectedQuotaProductIds"] = Strings(selected),
                ["quotaProductOrder"] = Strings(order),
                ["quotaSelectedTabId"] = selectedTab,
                ["quotaDisplayMode"] = quotaDisplayMode,
                ["recentUsageMetric"] = recentUsageMetric,
                ["quotaSelectionInitialized"] = true,
                ["zCodeQuotaRegion"] = region,
                ["egressMode"] = egress,
                ["updateChannel"] = updateChannel,
                ["autoCheckUpdates"] = autoCheckUpdates,
                ["lastSuccessfulSyncAt"] = lastSync.ToUnixTimeMilliseconds(),
            };
        }
    }

    /// <summary>The scene's readings of the enabled subscriptions.</summary>
    private JsonArray Quotas()
    {
        if (classicFixture != null) return classicFixture["get_rate_limits"]!.DeepClone().AsArray();
        var all = readings.For(scene);
        if (settingsScene?.Warnings == true)
            foreach (var q in DemoSettings.Warnings(readings)) all[(string)q["provider"]!] = q;
        return new JsonArray(Enabled.Where(all.ContainsKey).Select(id => (JsonNode)all[id].DeepClone()).ToArray());
    }

    /// <summary>
    /// The settings window's commands on made-up state: the login item, ZCode's
    /// keys (two flags, no key is kept), the Cursor sign-in, the card switches,
    /// the sync records, the extra directories, linking, reset, diagnostics.
    /// Null for a command this does not answer.
    /// </summary>
    private JsonElement? SettingsAnswer(FakeBackend fake, string name, JsonElement args)
    {
        switch (name)
        {
            case "get_launch_at_login":
                lock (gate) return Element(launchAtLogin);
            case "set_launch_at_login":
                lock (gate) launchAtLogin = args.GetProperty("enabled").GetBoolean();
                return Element(null);
            case "get_zcode_credential_status":
                lock (gate) return Element(new JsonObject { ["bigModelConfigured"] = bigModelKey, ["zAiConfigured"] = zAiKey });
            case "set_zcode_quota_region":
                lock (gate)
                {
                    region = args.GetProperty("region").GetString() ?? "bigModel";
                    if (!(region == "zAI" ? zAiKey : bigModelKey)) selected = selected.Where(p => p != "zcode").ToArray();
                }
                PublishSettings(fake);
                return Element(Quotas());
            case "set_zcode_api_key":
                lock (gate)
                {
                    region = args.GetProperty("region").GetString() ?? "bigModel";
                    bool set = args.GetProperty("apiKey").ValueKind == JsonValueKind.String && args.GetProperty("apiKey").GetString()!.Trim().Length > 0;
                    if (region == "zAI") zAiKey = set;
                    else bigModelKey = set;
                    if (!set) selected = selected.Where(p => p != "zcode").ToArray();
                }
                PublishSettings(fake);
                return Element(Quotas());
            case "set_quota_product_selected":
                lock (gate)
                {
                    var provider = args.GetProperty("provider").GetString() ?? "";
                    bool on = args.GetProperty("selected").GetBoolean();
                    selected = on ? selected.Append(provider).Distinct().ToArray() : selected.Where(p => p != provider).ToArray();
                    var rest = order.Where(p => p != provider).ToList();
                    order = [.. rest.Where(selected.Contains), .. on ? [provider] : Array.Empty<string>(), .. rest.Where(p => !selected.Contains(p)), .. on ? Array.Empty<string>() : [provider]];
                }
                PublishSettings(fake);
                return Element(Quotas());
            case "get_cursor_login":
                return Element(CursorLogin());
            case "start_cursor_login":
                lock (gate) { cursorState = "waiting"; cursorError = null; }
                return PublishCursor(fake);
            case "cancel_cursor_login":
            case "logout_cursor":
                lock (gate) { cursorState = "signedOut"; cursorEmail = null; cursorError = null; }
                return PublishCursor(fake);
            case "get_sync_history":
                lock (gate) return Element(history.DeepClone());
            case "get_extra_roots":
                lock (gate)
                {
                    if (settingsScene?.RootsError is { } error) throw new BackendException(new("backend", error));
                    var result = new JsonObject();
                    foreach (var (source, paths) in roots) result[source] = Strings(paths);
                    return Element(result);
                }
            case "add_extra_root":
            case "remove_extra_root":
                lock (gate)
                {
                    var source = args.GetProperty("source").GetString() ?? "codex";
                    var path = args.GetProperty("path").GetString() ?? "";
                    if (!roots.TryGetValue(source, out var list)) roots[source] = list = [];
                    if (name == "add_extra_root" && !list.Contains(path)) list.Add(path);
                    else if (name == "remove_extra_root") list.Remove(path);
                }
                return Element(null);
            case "start_device_link":
                return Element(new JsonObject { ["userCode"] = "WDJB-MJHT" });
            case "reset_config":
                lock (gate)
                {
                    linked = false;
                    cachedUsage = null;
                    roots.Clear();
                    history = [];
                    syncStatus = "idle";
                }
                PublishSafe(fake, new BackendEvent.SyncChanged(new SyncState("idle")));
                return Element(null);
            case "collect_diagnostics":
                return Element(JsonValue.Create(DemoSettings.Diagnostics));
            default:
                return null;
        }
    }

    private JsonObject CursorLogin()
    {
        lock (gate)
        {
            var login = new JsonObject { ["state"] = cursorState, ["supported"] = settingsScene?.CursorSupported ?? true };
            if (cursorEmail != null) login["email"] = cursorEmail;
            if (cursorError != null) login["error"] = cursorError;
            return login;
        }
    }

    private JsonElement PublishCursor(FakeBackend fake)
    {
        var login = CursorLogin();
        PublishSafe(fake, new BackendEvent.CursorLoginUpdated(Typed(login, b => b.GetCursorLoginAsync())));
        return Element(login);
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());

    private static JsonElement Element(JsonNode? node)
    {
        using var doc = JsonDocument.Parse(node?.ToJsonString() ?? "null");
        return doc.RootElement.Clone();
    }

    /// <summary>The shared contract sample's success value (embedded in the backend library).</summary>
    private static JsonElement Fixture(string name)
    {
        using Stream? stream = typeof(FakeBackend).Assembly.GetManifestResourceStream($"Fixtures.{name}.json");
        if (stream == null) throw new BackendException(new("unknownCommand", "后端不支持这个命令"));
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("value").Clone();
    }
}
