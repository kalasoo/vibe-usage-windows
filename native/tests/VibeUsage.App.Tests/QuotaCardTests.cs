using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;
using VibeUsage.Display;
using Xunit;
using B = VibeUsage.Backend;
using D = VibeUsage.Display;

namespace VibeUsage.App.Tests;

public class DisplayMappingTests
{
    private static D.QuotaSnapshot Map(string json) => DisplayMapping.Quota(Read(json));

    private static B.Quota Read(string json)
    {
        using var parser = new FakeBackend(new SynchronizationContext());
        using var doc = System.Text.Json.JsonDocument.Parse("[" + json + "]");
        var element = doc.RootElement.Clone();
        parser.Respond = (_, _) => Task.FromResult(element);
        return parser.GetRateLimitsAsync(false).GetAwaiter().GetResult()[0];
    }

    [Fact]
    public void CarriesWhatTheCardExplainsWith()
    {
        var s = Map("""
            {"provider":"codex","status":{"kind":"noData"},"source":"cache","emptyReason":"periodEnded",
             "liveFailure":{"code":"egressRegionUnsupported","region":"HK"},"signIn":"required"}
            """);
        Assert.Equal(D.QuotaSource.Cache, s.Source);
        Assert.Equal(D.EmptyReason.PeriodEnded, s.EmptyReason);
        Assert.Equal(D.Failure.EgressRegionUnsupported, s.LiveFailure);
        Assert.Equal("HK", s.EgressRegion);
        Assert.Equal(D.CursorSignIn.Required, s.SignIn);
        var http = Map("""{"provider":"codex","status":{"kind":"retryableError"},"liveFailure":{"code":"endpointHttpStatus","status":502}}""");
        Assert.Equal((D.Failure.EndpointHttpStatus, 502), (http.LiveFailure!.Value, http.HttpStatus!.Value));
    }

    [Theory]
    [InlineData("claudeBinaryNotFound", D.Failure.ClaudeBinaryNotFound)]
    [InlineData("desktopMixedOrganizations", D.Failure.DesktopMixedOrganizations)]
    [InlineData("credentialStoreUnavailable", D.Failure.CredentialStoreUnavailable)]
    [InlineData("cliRuntimeMissing", D.Failure.CliRuntimeMissing)]
    [InlineData("proxyUnsupported", D.Failure.ProxyUnsupported)]
    public void FailureCodesShareTheLibrarysNames(string code, D.Failure expected) =>
        Assert.Equal(expected, DisplayMapping.Failure(code));

    [Theory]
    [InlineData("somethingNew")]
    [InlineData("ProxyUnsupported")]
    [InlineData("")]
    public void UnknownCodesAreNotGuessed(string code) => Assert.Null(DisplayMapping.Failure(code));

    [Fact]
    public void UnknownReasonsSourcesAndSignInsStayNull()
    {
        var s = Map("""{"provider":"cursor","status":{"kind":"noData"},"source":"elsewhere","emptyReason":"later","signIn":"maybe"}""");
        Assert.Null(s.Source);
        Assert.Null(s.EmptyReason);
        Assert.Null(s.SignIn);
    }
}

public class DemoSceneTests
{
    private static async Task<(FakeBackend Backend, QuotaPanelDisplay Display)> Load(string id)
    {
        var scene = DemoScenes.For(new DemoScenario(id));
        var backend = DemoBackend.Create(new DemoScenario(id), new SynchronizationContext());
        var settings = await backend.GetSettingsAsync();
        var cache = await backend.GetCachedRateLimitsAsync();
        var products = await backend.GetQuotaProductsAsync();
        var enabled = settings.SelectedQuotaProductIds.Select(DisplayMapping.Provider).ToArray();
        var refreshing = QuotaRefresh.Reading(cache, settings.SelectedQuotaProductIds)?.Select(DisplayMapping.Provider).ToHashSet();
        var detected = products.Where(p => p.IsDetected).Select(p => DisplayMapping.Provider(p.Provider)).ToHashSet();
        var display = new QuotaPanelDisplay(cache.Snapshots.Select(DisplayMapping.Quota).ToArray(), enabled, scene.Selected,
            DemoBackend.Find(backend)!.Now, refreshing, detected);
        return (backend, display);
    }

    [Fact]
    public void EverySceneHasItsOwnId() =>
        Assert.Equal(DemoScenes.All.Length, DemoScenes.All.Select(s => s.Id).Distinct().Count());

    [Fact]
    public async Task EverySceneReadsThroughTheContract()
    {
        foreach (var scene in DemoScenes.All)
        {
            var (backend, display) = await Load(scene.Id);
            using var _ = backend;
            Assert.Equal(scene.Subscriptions.Length, display.Overview.Total);
            if (scene.Selected is { } selected && scene.Subscriptions.Length > 1) Assert.Equal(selected, display.Detail?.Provider);
        }
    }

    [Theory]
    [InlineData("win-zcode-needs-key", "请在设置中配置 BigModel API Key", "需 Key")]
    [InlineData("win-pause-hk", "网络出口在香港，已暂停读取", "已暂停读取")]
    [InlineData("win-not-installed", "未检测到安装", "未检测到安装")]
    [InlineData("win-unknown", "没读到额度，原因未知", "无数据")]
    [InlineData("win-never-read", "尚未读取", "尚未读取")]
    [InlineData("win-agy-not-installed", "请安装 agy 或 Antigravity", "读取失败")]
    [InlineData("win-desktop-orgs", "Claude 桌面端记录涉及多个组织，账号不明确", "读取失败")]
    [InlineData("win-period-grok", "账期已结束 · 用一次 Grok 后更新", "周期已结束")]
    [InlineData("state-cursor-signin-detail", "需要登录 Cursor", "需登录")]
    [InlineData("132m", "正在读取…", null)]
    public async Task WindowsStatesSayWhatTheDocsSay(string id, string title, string? comment)
    {
        var (backend, display) = await Load(id);
        using var _ = backend;
        Assert.Equal(title, display.Detail!.DetailTitle);
        Assert.Equal(comment, display.Detail.Comment);
    }

    [Fact]
    public async Task TheMacSampleReadsTheSameOnWindows()
    {
        var (backend, display) = await Load("131b");
        using var _ = backend;
        var codex = display.Detail!;
        Assert.Equal("Plus", codex.PlanLabel);
        Assert.Equal("重置券 ×2", codex.CreditsText);
        Assert.Equal(12, Math.Round(codex.RingCenter!.Remaining!.Value));
        Assert.Equal("5h", codex.RingCenter.Label);
        var (b2, claude) = await Load("132k");
        using var __ = b2;
        Assert.Equal("另有 1 项", claude.Detail!.FoldLabel);
        Assert.Equal("额外", claude.Detail.Rows[^1].Label);
    }

    [Fact]
    public async Task StartUpWaitReadsAsLoadingEverywhere()
    {
        var (backend, display) = await Load("win-starting");
        using var _ = backend;
        Assert.True((await backend.GetCachedRateLimitsAsync()) is { Refreshing: true, Providers.Length: 0 });
        Assert.True(display.IsRefreshing);
        Assert.All(display.Overview.Rows, r => Assert.True(r.ShowsSkeleton));
        Assert.All(display.Buttons, b => Assert.Equal("正在读取…", b.ButtonStatus));
    }

    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => callback(state);
    }

    [Fact]
    public async Task ClaudeShowsItsNewNumberWhileCodexIsStillReading()
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        var backend = DemoBackend.Create(DemoScenario.Subscriptions, new Inline());
        using var model = new AppModel(backend);
        await model.StartAsync();
        B.Quota[] rows = [new(B.Provider.Codex, new("noData")),
            new(B.Provider.ClaudeCode, new("ok"), FiveHour: new(23, WindowDuration: 18000))];
        backend.Publish(new BackendEvent.QuotasChanged(new(rows, true, [B.Provider.Codex])));

        QuotaPanelDisplay Display() => model.QuotaDisplay(DemoUsage.FixedNow(TimeZoneInfo.Local));
        model.Select(D.Provider.ClaudeCode);
        Assert.Equal(77d, Display().Detail!.ButtonRemaining);
        Assert.False(Display().IsRefreshing);
        model.Select(D.Provider.Codex);
        Assert.True(Display().IsRefreshing);
        Assert.True(Display().Detail!.ShowsSkeleton);
        Assert.True(model.QuotasBusy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshReadsTheVisibleScopeAndFinishesWithTheSameScope(bool detail)
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        var backend = DemoBackend.Create(DemoScenario.Subscriptions, new Inline());
        using var model = new AppModel(backend);
        await model.StartAsync();
        var done = new TaskCompletionSource<QuotaCache>();
        backend.Subscribe(e =>
        {
            if (e is BackendEvent.QuotasChanged { Value.Refreshing: false } q) done.TrySetResult(q.Value);
        });
        model.Select(detail ? D.Provider.Codex : null);
        QuotaPanelDisplay Display() => model.QuotaDisplay(DemoUsage.FixedNow(TimeZoneInfo.Local));
        model.RefreshQuotas(Display().Detail?.Provider);
        Assert.True(model.QuotasBusy);
        foreach (var provider in model.Enabled)
        {
            model.Select(provider);
            Assert.Equal(!detail || provider == D.Provider.Codex, Display().IsRefreshing);
        }
        model.Select(null);
        Assert.True(Display().IsRefreshing);
        var active = await backend.GetCachedRateLimitsAsync();
        Assert.Equal(detail ? B.Provider.Codex : (B.Provider?)null, active.Scope);
        Assert.Equal(detail ? [B.Provider.Codex] : model.Settings!.SelectedQuotaProductIds, active.Providers);
        var finished = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(active.Scope, finished.Scope);
        Assert.Equal(active.Providers, finished.Providers);
        Assert.False(model.QuotasBusy);
        Assert.False(Display().IsRefreshing);
    }

    [Fact]
    public async Task CodexFailureOffersRetryAndOnlyTheClickRequestsOneCodexRead()
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        var backend = DemoBackend.Create(new DemoScenario("win-http-502"), new Inline());
        var answer = backend.Respond!;
        var reads = new List<string>();
        backend.Respond = (name, args) =>
        {
            if (name == "get_rate_limits") reads.Add("all");
            if (name == "refresh_quota") reads.Add(args.GetProperty("provider").GetString()!);
            return answer(name, args);
        };
        using var model = new AppModel(backend);
        await model.StartAsync();
        model.Select(D.Provider.Codex);
        var card = model.QuotaDisplay(DemoUsage.FixedNow(TimeZoneInfo.Local)).Detail!;
        Assert.Equal("暂时读不到额度", card.DetailTitle);
        Assert.Equal("接口报错 502", card.DetailReason);
        Assert.Equal(QuotaAction.Retry, card.Action);
        Assert.Empty(reads);
        model.RefreshQuotas(card.Provider);
        Assert.Equal(new[] { "codex" }, reads);
    }

    [Fact]
    public async Task DraggedOrderIsKeptInMemory()
    {
        var backend = DemoBackend.Create(DemoScenario.Subscriptions, new SynchronizationContext());
        using var _ = backend;
        var changed = new TaskCompletionSource<AppSettings>();
        backend.Subscribe(e => { if (e is BackendEvent.SettingsChanged s) changed.TrySetResult(s.Value); });
        B.Provider[] order = [B.Provider.Codex, B.Provider.ClaudeCode, B.Provider.Cursor, B.Provider.Grok];
        await backend.UpdateSettingAsync(SettingChange.QuotaProductOrder(order));
        Assert.Equal(order, (await changed.Task.WaitAsync(TimeSpan.FromSeconds(10))).QuotaProductOrder);
        Assert.Equal(order, (await backend.GetSettingsAsync()).QuotaProductOrder);
    }
}

public class SubscriptionOrderTests
{
    private static readonly B.Provider[] Stored = [B.Provider.ClaudeCode, B.Provider.Codex, B.Provider.Cursor, B.Provider.Grok, B.Provider.KimiCode];
    private static readonly B.Provider[] Enabled = [B.Provider.ClaudeCode, B.Provider.Codex, B.Provider.Cursor, B.Provider.Grok];

    [Fact]
    public void DroppedOnAButtonGoesBeforeIt() =>
        Assert.Equal([B.Provider.ClaudeCode, B.Provider.Grok, B.Provider.Codex, B.Provider.Cursor, B.Provider.KimiCode],
            SubscriptionOrder.Move(Stored, Enabled, B.Provider.Grok, B.Provider.Codex));

    [Fact]
    public void PastTheLastButtonGoesAfterTheLastEnabled() =>
        Assert.Equal([B.Provider.Codex, B.Provider.Cursor, B.Provider.Grok, B.Provider.ClaudeCode, B.Provider.KimiCode],
            SubscriptionOrder.Move(Stored, Enabled, B.Provider.ClaudeCode, null));

    [Fact]
    public void NoChangeAndDisabledProductsDoNothing()
    {
        Assert.Null(SubscriptionOrder.Move(Stored, Enabled, B.Provider.Codex, B.Provider.Codex));
        Assert.Null(SubscriptionOrder.Move(Stored, Enabled, B.Provider.ClaudeCode, B.Provider.Codex));
        Assert.Null(SubscriptionOrder.Move(Stored, Enabled, B.Provider.KimiCode, B.Provider.Codex));
        Assert.Null(SubscriptionOrder.Move(Stored, Enabled, B.Provider.Grok, null));
    }

    [Fact]
    public void EnabledProductsMissingFromTheStoredOrderJoinIt() =>
        Assert.Equal([B.Provider.Codex, B.Provider.ClaudeCode],
            SubscriptionOrder.Move([], [B.Provider.ClaudeCode, B.Provider.Codex], B.Provider.Codex, B.Provider.ClaudeCode));
}

public class QuotaRefreshTests
{
    private static readonly B.Provider[] Enabled = [B.Provider.Codex, B.Provider.Grok];

    [Fact]
    public void AnyReadInFlightHoldsTheRefresh()
    {
        Assert.False(QuotaRefresh.Busy(null));
        Assert.False(QuotaRefresh.Busy(new QuotaCache([], false, [])));
        Assert.True(QuotaRefresh.Busy(new QuotaCache([], true, [B.Provider.Codex])));
        Assert.True(QuotaRefresh.Busy(new QuotaCache([], true, [])));
    }

    [Fact]
    public void TheStartUpWaitReadsEveryEnabledSubscription()
    {
        Assert.Null(QuotaRefresh.Reading(new QuotaCache([], false, [B.Provider.Codex]), Enabled));
        Assert.Equal([B.Provider.Codex], QuotaRefresh.Reading(new QuotaCache([], true, [B.Provider.Codex]), Enabled)!.ToArray());
        Assert.Equal(Enabled.ToHashSet(), QuotaRefresh.Reading(new QuotaCache([], true, []), Enabled));
    }
}
