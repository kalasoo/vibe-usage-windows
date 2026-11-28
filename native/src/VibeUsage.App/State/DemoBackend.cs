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

    public static FakeBackend Create(DemoScenario scenario, SynchronizationContext context)
    {
        var fake = new FakeBackend(context);
        var data = new DemoData(scenario, DemoUsage.FixedNow(TimeZoneInfo.Local));
        fake.Respond = (name, args) => data.AnswerAsync(fake, name, args);
        Running.AddOrUpdate(fake, data);
        return fake;
    }

    /// <summary>The demo behind a fake backend: its fixed clock and its active time (the real backend has no read for it yet).</summary>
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
    private bool refreshing;

    public const double TotalCost = 41.20;
    public const long TotalTokens = 65_500_000;

    private readonly DemoUsage usage;
    private UsageQuery? firstUsageRead;

    public DemoData(DemoScenario scenario, DateTimeOffset now)
    {
        scene = DemoScenes.For(scenario);
        this.now = now;
        readings = new DemoReadings(now);
        usage = new DemoUsage(scene, now, TimeZoneInfo.Local);
        lastSync = now.AddMinutes(-26);
        order = scene.Subscriptions;
    }

    public DemoScene Scene => scene;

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
        if (name is "fetch_usage" or "panel_opened")
        {
            var query = Typed(new JsonObject { ["query"] = JsonNode.Parse(args.GetProperty("query").GetRawText()), ["data"] = EmptyUsage() },
                b => b.CachedUsageAsync())!.Query;
            firstUsageRead ??= query;
            if (scene.UsageHangs || scene.SwitchTo != null && query != firstUsageRead)
                return new TaskCompletionSource<JsonElement>().Task;
            if (scene.UsageFails)
            {
                if (name == "fetch_usage") return Task.FromException<JsonElement>(new BackendException(new("backend", "读取失败")));
                PublishSafe(fake, new BackendEvent.UsageFailed(new UsageError(query, "读取失败")));
                return Task.FromResult(Element(null));
            }
            var data = usage.Response(query);
            if (name == "fetch_usage") return Task.FromResult(Element(data));
            var snapshot = Typed(new JsonObject { ["query"] = JsonNode.Parse(args.GetProperty("query").GetRawText()), ["data"] = data },
                b => b.CachedUsageAsync());
            PublishSafe(fake, new BackendEvent.UsageChanged(snapshot!));
            return Task.FromResult(Element(null));
        }
        return Task.FromResult(Answer(fake, name, args));
    }

    private static JsonObject EmptyUsage() => new() { ["buckets"] = new JsonArray(), ["hasAnyData"] = false };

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

    private string[] Enabled => scene.Subscriptions;

    public JsonElement Answer(FakeBackend fake, string name, JsonElement args)
    {
        switch (name)
        {
            case "get_app_status":
                return Element(new JsonObject
                {
                    ["configured"] = true,
                    ["hostname"] = "demo",
                    ["apiUrl"] = "https://example.invalid",
                    ["version"] = "0.8.0",
                    ["isDev"] = false,
                    ["runtimeAvailable"] = true,
                    ["testDiagnosticsAvailable"] = false,
                    ["updatesAvailable"] = true,
                });
            case "get_settings":
                return Element(Settings());
            case "get_cached_rate_limits":
                lock (gate)
                {
                    if (refreshing) return Element(Cache(Enabled));
                    // The start-up wait: refreshing, no providers named yet.
                    return Element(scene.StartupWait ? Cache([], refreshingFlag: true) : Cache(scene.Refreshing));
                }
            case "get_rate_limits":
                StartRefresh(fake);
                return Element(Quotas());
            case "get_quota_products":
                return Element(Products());
            case "update_setting":
                return Element(UpdateSetting(fake, args));
            case "cached_usage":
                // Nothing read before this start: the panel reads on its first open.
                return Element(null);
            case "get_sync_state":
                return Element(SyncState("idle"));
            case "get_update_info":
                return Element(null);
            case "trigger_sync":
                fake.Publish(new BackendEvent.SyncChanged(new SyncState("syncing")));
                _ = FinishSync(fake);
                return Element(null);
            case "settings_shown":
            case "open_external":
                return Element(null);
            default:
                return Fixture(name);
        }
    }

    private JsonObject Cache(string[] reading, bool? refreshingFlag = null) => new()
    {
        ["snapshots"] = Quotas(),
        ["refreshing"] = refreshingFlag ?? reading.Length > 0,
        ["providers"] = Strings(reading),
    };

    /// <summary>「刷新额度」: every enabled subscription reads for a moment, then the same numbers come back.</summary>
    private void StartRefresh(FakeBackend fake)
    {
        lock (gate)
        {
            if (refreshing) return;
            refreshing = true;
        }
        Publish(fake, Cache(Enabled));
        _ = FinishRefresh(fake);
    }

    private async Task FinishRefresh(FakeBackend fake)
    {
        await Task.Delay(2500).ConfigureAwait(false);
        lock (gate) refreshing = false;
        Publish(fake, Cache([]));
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
            ["isDetected"] = !scene.NotDetected.Contains(p.Id),
        }).ToArray());
    }

    /// <summary>The only setting the panel writes is the subscriptions' order (dragging a round button); kept in memory.</summary>
    private JsonObject UpdateSetting(FakeBackend fake, JsonElement args)
    {
        if (args.TryGetProperty("change", out var change) && change.TryGetProperty("quotaProductOrder", out var list))
        {
            lock (gate) order = list.EnumerateArray().Select(e => e.GetString() ?? "").Where(e => e.Length > 0).ToArray();
        }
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

    private JsonObject SyncState(string status) => new()
    {
        ["status"] = status,
        ["lastSyncAt"] = lastSync.ToUnixTimeMilliseconds(),
    };

    private JsonObject Settings() => new()
    {
        ["showCostInTray"] = true,
        ["showTokensInTray"] = false,
        ["codexRateLimitEnabled"] = true,
        ["claudeRateLimitEnabled"] = true,
        ["selectedQuotaProductIds"] = Strings(Enabled),
        ["quotaProductOrder"] = Strings(order),
        ["quotaSelectedTabId"] = null,
        ["quotaSelectionInitialized"] = true,
        ["zCodeQuotaRegion"] = "bigModel",
        ["egressMode"] = "auto",
        ["lastSuccessfulSyncAt"] = lastSync.ToUnixTimeMilliseconds(),
    };

    /// <summary>The scene's readings of the enabled subscriptions.</summary>
    private JsonArray Quotas()
    {
        var all = readings.For(scene);
        return new JsonArray(Enabled.Select(id => (JsonNode)all[id].DeepClone()).ToArray());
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
