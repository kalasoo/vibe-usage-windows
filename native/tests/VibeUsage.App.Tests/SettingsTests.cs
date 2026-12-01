using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VibeUsage.App.Settings;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;
using Xunit;

namespace VibeUsage.App.Tests;

/// <summary>The settings window's rules (Mac <c>SettingsModelTests</c> where they match, Windows reasons from the Tauri settings).</summary>
public class SettingsRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 15, 42, 0, TimeSpan.FromHours(8));

    private static QuotaProduct Product(Provider p, bool detected = true, string availability = "ready") => new(p, p.ToString(), availability, detected);

    private static Quota Q(Provider p, string kind, string? failure = null, string? empty = null, string? signIn = null, double? fetched = 1) =>
        new(p, new QuotaStatus(kind), LiveFailure: failure == null ? null : new QuotaFailure(failure), EmptyReason: empty, SignIn: signIn, FetchedAt: fetched);

    [Fact]
    public void StatusColumnShowsDetectionWhenNothingNeedsTheUser()
    {
        Assert.Equal((StatusKind.Ok, "已检测"), SettingsRules.QuotaStatus(Product(Provider.Codex), false));
        Assert.Equal((StatusKind.None, "未检测到"), SettingsRules.QuotaStatus(Product(Provider.OpenCodeGo, detected: false), false));
        Assert.Equal((StatusKind.Warning, "需 Key"), SettingsRules.QuotaStatus(Product(Provider.ZCode), zCodeKeyConfigured: false));
        Assert.Equal((StatusKind.Ok, "已检测"), SettingsRules.QuotaStatus(Product(Provider.ZCode), zCodeKeyConfigured: true));
        Assert.Equal((StatusKind.Warning, "已失效"), SettingsRules.QuotaStatus(Product(Provider.Cursor), false, cursorSignInEnded: true));
        Assert.Equal((StatusKind.Ok, "已检测 · 待接入"), SettingsRules.QuotaStatus(Product(Provider.Grok, availability: "pendingProtocol"), false));
    }

    [Fact]
    public void StatusColumnNamesWhatIsMissing()
    {
        (StatusKind, string) S(Provider p, Quota q, bool zKey = false) => SettingsRules.QuotaStatus(Product(p), zKey, q);
        // The Mac's 「quotas-status」 render.
        Assert.Equal((StatusKind.Warning, "已失效"), S(Provider.Codex, Q(Provider.Codex, "unauthorized")));
        Assert.Equal((StatusKind.Warning, "已失效"), S(Provider.Cursor, Q(Provider.Cursor, "noData", signIn: "expired")));
        Assert.Equal((StatusKind.Warning, "需登录"), S(Provider.Cursor, Q(Provider.Cursor, "noData", signIn: "required")));
        Assert.Equal((StatusKind.Warning, "已暂停"), S(Provider.Grok, Q(Provider.Grok, "ok", "egressRegionUnsupported")));
        Assert.Equal((StatusKind.Warning, "超时"), S(Provider.Antigravity, Q(Provider.Antigravity, "retryableError", "cliTimedOut")));
        Assert.Equal((StatusKind.Error, "出错"), S(Provider.KimiCode, Q(Provider.KimiCode, "error")));
        // Login and keys.
        Assert.Equal((StatusKind.Warning, "需 Key"), S(Provider.ZCode, Q(Provider.ZCode, "unauthorized", "credentialsNotFound")));
        Assert.Equal((StatusKind.Warning, "Key 无效"), S(Provider.ZCode, Q(Provider.ZCode, "unauthorized"), zKey: true));
        Assert.Equal((StatusKind.Warning, "需登录"), S(Provider.Antigravity, Q(Provider.Antigravity, "unauthorized", "credentialsRejected")));
        Assert.Equal((StatusKind.Warning, "需打开"), S(Provider.OpenCodeGo, Q(Provider.OpenCodeGo, "unauthorized", "credentialsExpired")));
        Assert.Equal((StatusKind.Warning, "需登录"), S(Provider.OpenCodeGo, Q(Provider.OpenCodeGo, "unauthorized")));
        // Empty states and Windows-only reasons.
        Assert.Equal((StatusKind.Warning, "未用订阅登录"), S(Provider.ClaudeCode, Q(Provider.ClaudeCode, "noData", empty: "sessionWithoutPlanLimits")));
        Assert.Equal((StatusKind.Warning, "不适用"), S(Provider.KimiCode, Q(Provider.KimiCode, "noData", empty: "sessionWithoutPlanLimits")));
        Assert.Equal((StatusKind.Warning, "已用满"), S(Provider.Codex, Q(Provider.Codex, "noData", empty: "limitReached")));
        Assert.Equal((StatusKind.Warning, "未读取"), S(Provider.Codex, Q(Provider.Codex, "noData", fetched: null)));
        Assert.Equal((StatusKind.Warning, "无数据"), S(Provider.Codex, Q(Provider.Codex, "noData")));
        Assert.Equal((StatusKind.Warning, "读不了"), S(Provider.ClaudeCode, Q(Provider.ClaudeCode, "retryableError", "credentialStoreUnavailable")));
        Assert.Equal((StatusKind.Warning, "已过期"), S(Provider.ClaudeCode, Q(Provider.ClaudeCode, "retryableError", "desktopRecordStale")));
        Assert.Equal((StatusKind.Warning, "未启用"), S(Provider.Codex, Q(Provider.Codex, "disabled")));
        // A code this build does not know: the generic word, never a guess.
        Assert.Equal((StatusKind.Warning, "失败"), S(Provider.Codex, Q(Provider.Codex, "retryableError", "somethingNew")));
    }

    [Fact]
    public void OnlyEnabledSettledReadingsWarn()
    {
        var selected = new[] { Provider.Codex, Provider.Grok };
        var cache = new QuotaCache([Q(Provider.Codex, "unauthorized"), Q(Provider.Grok, "ok"), Q(Provider.Cursor, "unauthorized")], false, []);
        Assert.NotNull(SettingsRules.WarningSnapshot(Provider.Codex, selected, cache));
        Assert.Null(SettingsRules.WarningSnapshot(Provider.Grok, selected, cache));
        Assert.Null(SettingsRules.WarningSnapshot(Provider.Cursor, selected, cache));
        // Being read: the previous warning steps aside; the start-up wait names nobody and counts for all.
        Assert.Null(SettingsRules.WarningSnapshot(Provider.Codex, selected, cache with { Refreshing = true, Providers = [Provider.Codex] }));
        Assert.NotNull(SettingsRules.WarningSnapshot(Provider.Codex, selected, cache with { Refreshing = true, Providers = [Provider.Grok] }));
        Assert.Null(SettingsRules.WarningSnapshot(Provider.Codex, selected, cache with { Refreshing = true, Providers = [] }));
        // Numbers kept while the egress check pauses still warn.
        var paused = new QuotaCache([Q(Provider.Grok, "ok", "proxyNotDetected")], false, []);
        Assert.NotNull(SettingsRules.WarningSnapshot(Provider.Grok, selected, paused));
    }

    private static readonly Provider[] Catalog = [Provider.Codex, Provider.ClaudeCode, Provider.Cursor, Provider.KimiCode, Provider.Grok, Provider.OpenCodeGo, Provider.ZCode, Provider.Antigravity];

    [Fact]
    public void TableOrderPutsEnabledFirstAndKeepsTheStoredOrder()
    {
        var order = SettingsRules.TabOrder(Catalog, [Provider.Grok, Provider.ClaudeCode], [Provider.ClaudeCode, Provider.Codex, Provider.Grok]);
        Assert.Equal([Provider.ClaudeCode, Provider.Grok, Provider.Codex, Provider.Cursor, Provider.KimiCode, Provider.OpenCodeGo, Provider.ZCode, Provider.Antigravity], order);
        Assert.Equal(Catalog, SettingsRules.TabOrder(Catalog, [], []));
    }

    [Fact]
    public void DropsStayInTheDraggedGroup()
    {
        Provider[] on = [Provider.ClaudeCode, Provider.Codex, Provider.Cursor];
        Provider[] off = [Provider.Grok, Provider.ZCode];
        Assert.Equal((true, (Provider?)Provider.Codex), SettingsRules.DropTarget(Provider.Cursor, Provider.Codex, false, on, off));
        Assert.Equal((true, (Provider?)Provider.Cursor), SettingsRules.DropTarget(Provider.ClaudeCode, Provider.Codex, true, on, off));
        Assert.Equal((true, (Provider?)null), SettingsRules.DropTarget(Provider.ClaudeCode, Provider.Cursor, true, on, off));
        Assert.False(SettingsRules.DropTarget(Provider.ClaudeCode, Provider.Grok, false, on, off).Ok);
        Assert.False(SettingsRules.DropTarget(null, Provider.Grok, false, on, off).Ok);
    }

    [Fact]
    public void MovingWritesTheWholeOrderOrNothing()
    {
        Provider[] order = [Provider.ClaudeCode, Provider.Codex, Provider.Cursor, Provider.Grok, Provider.ZCode];
        Provider[] selected = [Provider.ClaudeCode, Provider.Codex, Provider.Cursor];
        Assert.Equal([Provider.Cursor, Provider.ClaudeCode, Provider.Codex, Provider.Grok, Provider.ZCode],
            SettingsRules.Move(order, selected, Provider.Cursor, Provider.ClaudeCode));
        // Past the last row of its own group, not the first of the other.
        Assert.Equal([Provider.Codex, Provider.Cursor, Provider.ClaudeCode, Provider.Grok, Provider.ZCode],
            SettingsRules.Move(order, selected, Provider.ClaudeCode, null));
        Assert.Equal([Provider.ClaudeCode, Provider.Codex, Provider.Cursor, Provider.ZCode, Provider.Grok],
            SettingsRules.Move(order, selected, Provider.Grok, null));
        Assert.Null(SettingsRules.Move(order, selected, Provider.Codex, Provider.Cursor));
        Assert.Null(SettingsRules.Move(order, selected, Provider.Codex, Provider.Codex));
    }

    [Fact]
    public void ArrivalsOpenOnlyWhatStandsBetweenTheUserAndACard()
    {
        Assert.True(SettingsRules.OpensConfiguration(Provider.ZCode, zCodeKeyConfigured: false, cursorNeedsSignIn: false));
        Assert.False(SettingsRules.OpensConfiguration(Provider.ZCode, zCodeKeyConfigured: true, cursorNeedsSignIn: true));
        Assert.True(SettingsRules.OpensConfiguration(Provider.Cursor, false, cursorNeedsSignIn: true));
        Assert.False(SettingsRules.OpensConfiguration(Provider.Codex, false, true));
        var supported = new CursorLogin("signedOut", true);
        Assert.True(SettingsRules.CursorConfigurable(supported));
        Assert.False(SettingsRules.CursorConfigurable(new CursorLogin("signedOut", null)));
        Assert.True(SettingsRules.CursorConfigurable(new CursorLogin("expired", false, "a@b.c")));
        Assert.True(SettingsRules.CursorSignInNeeded(supported, Q(Provider.Cursor, "noData", signIn: "required")));
        Assert.False(SettingsRules.CursorSignInNeeded(supported, Q(Provider.Cursor, "ok")));
        Assert.True(SettingsRules.CursorSignInNeeded(new CursorLogin("expired", true), null));
    }

    [Fact]
    public void CursorRowWordsAndButtons()
    {
        string Words(CursorRow r) => $"{r.Text}|{string.Join(",", r.Actions.Select(a => a.Label))}|{r.Error}";
        Assert.Equal("未登录|登录|", Words(SettingsRules.Cursor(new CursorLogin("signedOut", true))));
        Assert.Equal("||", Words(SettingsRules.Cursor(new CursorLogin("signedOut", false, Error: "timeout"))));
        Assert.Equal(SettingsRules.CursorWaitingText + "|取消|", Words(SettingsRules.Cursor(new CursorLogin("waiting", true, Error: "timeout"))));
        Assert.Equal("name@example.com|退出|", Words(SettingsRules.Cursor(new CursorLogin("signedIn", true, "name@example.com"))));
        Assert.Equal("Cursor 账号|退出|", Words(SettingsRules.Cursor(new CursorLogin("signedIn", null))));
        Assert.Equal("登录已失效|退出,重新登录|", Words(SettingsRules.Cursor(new CursorLogin("expired", true))));
        Assert.Equal("登录已失效|退出|", Words(SettingsRules.Cursor(new CursorLogin("expired", false))));
        Assert.Equal("未登录|登录|5 分钟内没有确认，已取消登录", Words(SettingsRules.Cursor(new CursorLogin("signedOut", true, Error: "timeout"))));
    }

    [Fact]
    public void SyncLineBarsAndSidebarDot()
    {
        Assert.Equal(new SyncLine(null, "—"), SettingsRules.Sync(new SyncState("error", "x"), configured: false, Now, Now));
        Assert.Equal(new SyncLine(null, "同步中…", true), SettingsRules.Sync(new SyncState("syncing"), true, Now, Now));
        Assert.Equal(new SyncLine(StatusKind.Error, "API Key 无效"), SettingsRules.Sync(new SyncState("error", "API Key 无效"), true, Now, Now));
        Assert.Equal(new SyncLine(StatusKind.Error, "同步失败"), SettingsRules.Sync(new SyncState("error"), true, Now, Now));
        Assert.Equal(new SyncLine(StatusKind.Ok, "正常 · 26 分钟前"), SettingsRules.Sync(new SyncState("success"), true, Now.AddMinutes(-26), Now));
        Assert.Equal(new SyncLine(StatusKind.Ok, "正常"), SettingsRules.Sync(new SyncState("idle"), true, null, Now));
        Assert.True(SettingsRules.SidebarDot(new SyncState("error"), true));
        Assert.False(SettingsRules.SidebarDot(new SyncState("error"), false));
        Assert.False(SettingsRules.SidebarDot(new SyncState("syncing"), true));
        // Newest first in, oldest first out; at most ten.
        var records = Enumerable.Range(0, 12).Select(i => new SyncRecord((ulong)(100 - i), "scheduled", i < 2 ? "failed" : "success", 1)).ToArray();
        var bars = SettingsRules.Bars(records);
        Assert.Equal(10, bars.Length);
        Assert.Equal([true, true, true, true, true, true, true, true, false, false], bars);
    }

    [Fact]
    public void AboutVersionLinksAndText()
    {
        var status = new AppStatus(true, "h", "https://vibefriends.com/api", "0.8.0", false, true, false, UpdatesAvailable: true);
        Assert.Equal("0.8.0", SettingsRules.Version(status));
        Assert.Equal("0.8.0 · 外测", SettingsRules.Version(status with { UpdatesAvailable = false }));
        Assert.Equal("https://vibefriends.com", SettingsRules.SiteUrl(status.ApiUrl));
        Assert.Equal("http://localhost:3000", SettingsRules.SiteUrl("http://localhost:3000"));
        Assert.Null(SettingsRules.SiteUrl("file:///c:/x"));
        Assert.Null(SettingsRules.SiteUrl(null));
        Assert.Equal([("版本 ", false), ("0.8.1 (47)", true)], SettingsRules.Runs("版本 0.8.1 (47)"));
        Assert.Equal([("正常 · ", false), ("26", true), (" 分钟前", false)], SettingsRules.Runs("正常 · 26 分钟前"));
        Assert.Equal("你拒绝了链接请求。", SettingsRules.RelinkError(new DeviceLinkState("denied")));
        Assert.Equal("服务端返回未知错误：boom", SettingsRules.RelinkError(new DeviceLinkState("error", "boom")));
    }

    [Fact]
    public void LongPathsAreCutInTheMiddle()
    {
        const string path = @"C:\Users\demo\AppData\Roaming\agents\workspace-0042\sandbox\profile-3\.codex";
        Assert.Equal(path, SettingsRules.MiddleTruncate(path, 1000, s => s.Length));
        var cut = SettingsRules.MiddleTruncate(path, 40, s => s.Length);
        Assert.True(cut.Length <= 40);
        Assert.Contains("…", cut);
        Assert.StartsWith(@"C:\Users\demo", cut);
        Assert.EndsWith(@"profile-3\.codex", cut);
    }

    [Fact]
    public void PagesHaveTheMacOrderAndNames()
    {
        Assert.Equal(["通用", "订阅配额", "数据同步", "数据目录", "关于"], SettingsRules.Pages.Select(SettingsRules.Title));
        foreach (var p in SettingsRules.Pages) Assert.Equal(p, SettingsRules.ParsePage(SettingsRules.Key(p)));
        Assert.Null(SettingsRules.ParsePage("nope"));
    }

    [Fact]
    public void EverySettingsSceneIsUniqueAndOnAPage()
    {
        Assert.Equal(DemoSettings.All.Length, DemoSettings.All.Select(s => s.Id).Distinct().Count());
        Assert.All(DemoSettings.All, s => Assert.NotNull(SettingsRules.ParsePage(s.Page)));
        Assert.StartsWith("Vibe Usage 原生版诊断报告", DemoSettings.Diagnostics);
    }
}

/// <summary>
/// The settings window's model on the fake backend: what each page asks the
/// backend for. Opening the window, 数据同步 and 关于 ask only for local
/// state; 订阅配额 asks the CLI whether it offers the Cursor sign-in;
/// diagnostics are collected only on a click.
/// </summary>
public class SettingsModelTests
{
    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    /// <summary>Commands that read only this machine (files, settings, the registry, the credential store, the backend's memory).</summary>
    internal static readonly string[] Local =
    [
        "get_app_status", "get_settings", "get_sync_state", "get_cached_rate_limits", "cached_usage", "get_quota_products",
        "get_launch_at_login", "get_sync_history", "get_update_info", "get_zcode_credential_status", "get_cursor_login",
    ];

    private static (AppModel App, SettingsModel Settings, ConcurrentQueue<string> Sent) Start(string? scene = null,
        SynchronizationContext? eventContext = null)
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        SynchronizationContext.SetSynchronizationContext(new Inline());
        var backend = DemoBackend.Create(DemoScenario.Subscriptions, eventContext ?? SynchronizationContext.Current!, scene == null ? null : DemoSettings.Find(scene));
        var sent = new ConcurrentQueue<string>();
        var inner = backend.Respond!;
        backend.Respond = (name, args) =>
        {
            sent.Enqueue(name);
            return inner(name, args);
        };
        var app = new AppModel(backend);
        app.StartAsync().GetAwaiter().GetResult();
        var settings = new SettingsModel(app);
        while (sent.TryDequeue(out _)) { }
        return (app, settings, sent);
    }

    private static void WaitFor(Func<bool> done)
    {
        for (int i = 0; i < 300 && !done(); i++) Thread.Sleep(10);
        Assert.True(done());
    }

    [Fact]
    public void ChangingQuotaDisplayReusesTheVisibleReadings()
    {
        var (app, settings, sent) = Start();
        var codex = app.QuotaDisplay(app.Now).Buttons.Single(s => s.Provider == Display.Provider.Codex);
        Assert.Equal(88, codex.ButtonPercent);
        settings.SetQuotaDisplayMode(QuotaDisplayMode.Remaining);
        WaitFor(() => app.QuotaMode == Display.QuotaDisplayMode.Remaining);
        codex = app.QuotaDisplay(app.Now).Buttons.Single(s => s.Provider == Display.Provider.Codex);
        Assert.Equal(12, codex.ButtonPercent);
        Assert.Equal(new[] { "update_setting" }, sent.ToArray());
    }

    [Fact]
    public void OpeningSettingsAndViewingSyncRecordsAndAboutReadsOnlyLocalState()
    {
        var (_, settings, sent) = Start("sync");
        settings.Shown(SettingsDestination.Default);
        Assert.Equal(SettingsPage.General, settings.Page);
        WaitFor(() => settings.LaunchAtLogin != null);
        settings.ShowPage(SettingsPage.Sync);
        WaitFor(() => settings.History.Length == 10);
        settings.ShowPage(SettingsPage.About);
        settings.ShowPage(SettingsPage.General);
        var names = sent.ToArray();
        Assert.Contains("get_sync_history", names);
        Assert.Contains("get_launch_at_login", names);
        Assert.All(names, n => Assert.Contains(n, Local));
    }

    [Fact]
    public void CursorSupportIsCheckedOnlyOnEnteringTheQuotaPage()
    {
        var (_, settings, sent) = Start("quotas");
        settings.Shown(SettingsDestination.Default);
        settings.ShowPage(SettingsPage.About);
        settings.Shown(SettingsDestination.Default);
        Assert.Equal(SettingsPage.About, settings.Page);
        Assert.DoesNotContain("settings_shown", sent);

        settings.Shown(new SettingsDestination.Quotas());
        WaitFor(() => settings.Products != null && settings.Cursor != null && settings.ZCodeStatus != null);
        Assert.Equal(SettingsPage.Quotas, settings.Page);
        var before = sent.ToArray();
        settings.Shown(SettingsDestination.Default);
        Assert.Equal(SettingsPage.Quotas, settings.Page);
        Assert.Equal(before, sent.ToArray());
        settings.Shown(new SettingsDestination.Quotas());
        Assert.Single(sent, n => n == "settings_shown");

        settings.Hidden();
        settings.Shown(SettingsDestination.Default);
        Assert.Equal(SettingsPage.General, settings.Page);
        Assert.Single(sent, n => n == "settings_shown");

        settings.ShowPage(SettingsPage.Quotas);
        var names = sent.ToArray();
        Assert.Equal(2, names.Count(n => n == "settings_shown"));
        Assert.All(names.Where(n => n != "settings_shown"), n => Assert.Contains(n, Local));

        settings.Shown(new SettingsDestination.OnPage(SettingsPage.General));
        Assert.Equal(SettingsPage.General, settings.Page);
    }

    [Fact]
    public void DirectoryVisitsShareThePendingReadAndRefreshAfterEachEdit()
    {
        var (app, settings, sent) = Start("directories");
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        var release = new TaskCompletionSource();
        fake.Respond = async (name, args) =>
        {
            var value = await respond(name, args);
            if (name == "get_extra_roots") await release.Task;
            return value;
        };
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Directories));
        settings.ShowPage(SettingsPage.About);
        settings.ShowPage(SettingsPage.Directories);
        release.SetResult();
        WaitFor(() => settings.Roots != null);
        settings.Hidden();
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Directories));
        Assert.Equal(1, sent.Count(n => n == "get_extra_roots"));

        const string path = @"C:\fixture\grok";
        settings.EditRoot(RootSource.Grok, path, add: true);
        WaitFor(() => !settings.RootsBusy);
        Assert.Contains(path, settings.RootsOf(RootSource.Grok));
        settings.EditRoot(RootSource.Grok, path, add: false);
        WaitFor(() => !settings.RootsBusy);
        Assert.DoesNotContain(path, settings.RootsOf(RootSource.Grok));
        settings.ShowPage(SettingsPage.About);
        settings.ShowPage(SettingsPage.Directories);
        Assert.Equal(3, sent.Count(n => n == "get_extra_roots"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedDirectoryReadRetriesOnTheNextVisitAndReusesTheSuccessfulResult(bool afterEdit)
    {
        var (app, settings, sent) = Start("directories");
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        bool failRead = !afterEdit;
        fake.Respond = async (name, args) =>
        {
            var result = await respond(name, args);
            if (name == "get_extra_roots" && failRead) throw new BackendException(new("backend", "CLI 配置操作超时"));
            return result;
        };
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Directories));
        const string path = @"C:\fixture\grok";
        if (afterEdit)
        {
            WaitFor(() => settings.Roots != null);
            failRead = true;
            settings.EditRoot(RootSource.Grok, path, add: true);
        }
        WaitFor(() => settings.RootsError == "CLI 配置操作超时");
        int reads = afterEdit ? 2 : 1;
        Assert.Equal(reads, sent.Count(n => n == "get_extra_roots"));
        failRead = false;
        settings.Hidden();
        settings.Shown(SettingsDestination.Default);
        Assert.Equal(reads, sent.Count(n => n == "get_extra_roots"));
        settings.ShowPage(SettingsPage.Directories);
        WaitFor(() => settings.Roots != null && settings.RootsError == null);
        Assert.Single(settings.RootsOf(RootSource.Codex));
        if (afterEdit) Assert.Contains(path, settings.RootsOf(RootSource.Grok));
        settings.ShowPage(SettingsPage.About);
        settings.ShowPage(SettingsPage.Directories);
        Assert.Equal(reads + 1, sent.Count(n => n == "get_extra_roots"));
    }

    [Fact]
    public void ResetDiscardsListedDirectoriesAndReadsAgainOnTheNextVisit()
    {
        var (app, settings, sent) = Start("directories");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Directories));
        WaitFor(() => settings.Roots != null);
        Assert.Single(settings.RootsOf(RootSource.Codex));
        settings.ShowPage(SettingsPage.Sync);
        settings.ResetConfig();
        WaitFor(() => !app.IsConfigured);
        Assert.Null(settings.Roots);
        Assert.Single(sent, n => n == "get_extra_roots");
        settings.ShowPage(SettingsPage.Directories);
        WaitFor(() => settings.Roots != null);
        Assert.Empty(settings.RootsOf(RootSource.Codex));
        Assert.Equal(2, sent.Count(n => n == "get_extra_roots"));
    }

    [Fact]
    public void DiagnosticsAreCollectedOnlyOnAClickAndThePreviewIsWhatWasCopied()
    {
        var (_, settings, sent) = Start("about");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.About));
        Assert.DoesNotContain("collect_diagnostics", sent);
        string? copied = null;
        settings.CollectDiagnostics(text => { copied = text; return true; });
        WaitFor(() => settings.DiagnosticsText != null);
        Assert.Equal(1, sent.Count(n => n == "collect_diagnostics"));
        Assert.Equal(copied, settings.DiagnosticsText);
        Assert.True(settings.DiagnosticsCopied);
        Assert.StartsWith("Vibe Usage 原生版诊断报告", settings.DiagnosticsText);

        settings.CollectDiagnostics(_ => false);
        WaitFor(() => !settings.DiagnosticsBusy);
        Assert.False(settings.DiagnosticsCopied);
        Assert.Equal("复制失败，请手动复制下面的内容", settings.DiagnosticsMessage);
        // Closing the window forgets it, like a new Mac settings window.
        settings.Hidden();
        Assert.Null(settings.DiagnosticsText);
    }

    [Fact]
    public void TheCursorSignInLineOpensTheCursorRow()
    {
        var (_, settings, _) = Start("quotas");
        settings.Shown(new SettingsDestination.Quotas(Provider.Cursor, SignIn: true));
        WaitFor(() => settings.Flash == Provider.Cursor);
        Assert.Equal(SettingsPage.Quotas, settings.Page);
        Assert.Contains(Provider.Cursor, settings.Expanded);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public void CursorArrivalWaitsForTheCapabilityResult(bool? supported, bool alreadyOnQuotas)
    {
        var (app, settings, sent) = Start("quotas");
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        using var unknown = JsonDocument.Parse("""{"state":"signedOut","supported":null}""");
        fake.Respond = (name, args) => name == "get_cursor_login"
            ? Task.FromResult(unknown.RootElement.Clone())
            : respond(name, args);
        if (alreadyOnQuotas) settings.Shown(new SettingsDestination.Quotas());
        settings.Shown(new SettingsDestination.Quotas(Provider.Cursor, SignIn: true));
        WaitFor(() => settings.Cursor != null);
        Assert.Null(settings.Flash);
        fake.Publish(new BackendEvent.CursorLoginUpdated(new CursorLogin("signedOut", supported)));
        WaitFor(() => settings.Flash == Provider.Cursor);
        Assert.Equal(supported == true, settings.Expanded.Contains(Provider.Cursor));
        fake.Publish(new BackendEvent.CursorLoginUpdated(new CursorLogin("signedOut", true)));
        Assert.Equal(1, settings.FlashRequest);
        Assert.Single(sent, n => n == "settings_shown");
    }

    [Fact]
    public void TheGearLandsOnQuotasAndTheZCodeArrivalOpensItsKeyOnlyWithoutOne()
    {
        var (_, settings, _) = Start("quotas");
        settings.Shown(new SettingsDestination.Quotas(Provider.ZCode));
        WaitFor(() => settings.Flash == Provider.ZCode);
        Assert.Contains(Provider.ZCode, settings.Expanded);

        var (_, saved, _) = Start("quotas-zcode-saved");
        saved.Shown(new SettingsDestination.Quotas(Provider.ZCode));
        WaitFor(() => saved.Flash == Provider.ZCode);
        Assert.DoesNotContain(Provider.ZCode, saved.Expanded);
    }

    [Fact]
    public void ZCodeKeySavedThenRemovedTurnsTheSwitchOff()
    {
        var (app, settings, _) = Start("quotas-all-on");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Quotas));
        WaitFor(() => settings.ZCodeStatus != null);
        Assert.True(settings.ZCodeConfigured);
        settings.RemoveZCodeKey();
        WaitFor(() => !settings.ZCodeConfigured);
        Assert.DoesNotContain(Provider.ZCode, app.Settings!.SelectedQuotaProductIds);
        settings.ZCodeDraft = "  fixture-key  ";
        settings.SaveZCodeKey();
        WaitFor(() => settings.ZCodeConfigured);
        Assert.Equal("", settings.ZCodeDraft);
        // Saving never turns the switch on.
        Assert.DoesNotContain(Provider.ZCode, app.Settings!.SelectedQuotaProductIds);
    }

    [Fact]
    public void DraggingARowWritesThePanelsOrder()
    {
        var (app, settings, sent) = Start("quotas");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Quotas));
        WaitFor(() => settings.Products != null);
        settings.Move(Provider.Grok, Provider.ClaudeCode);
        WaitFor(() => app.Settings!.QuotaProductOrder[0] == Provider.Grok);
        Assert.Contains("update_setting", sent);
        Assert.Equal([Provider.Grok, Provider.ClaudeCode, Provider.Codex, Provider.Cursor], settings.TabOrder.Take(4));
    }

    [Fact]
    public async Task DraggingADisabledRowPreservesSelectionOrderWithoutAStoredOrder()
    {
        var (app, settings, _) = Start("quotas");
        await app.Backend.UpdateSettingAsync(SettingChange.QuotaProductOrder([]));
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Quotas));
        WaitFor(() => settings.Products != null);
        var enabled = app.Enabled.Select(DisplayMapping.Backend).ToArray();
        Assert.Equal(enabled, settings.TabOrder.Where(settings.IsSelected));
        settings.Move(Provider.ZCode, Provider.KimiCode);
        WaitFor(() => app.Settings!.QuotaProductOrder.Length > 0);
        Assert.Equal(enabled, app.Enabled.Select(DisplayMapping.Backend));
        Assert.Equal(Provider.ZCode, settings.TabOrder[enabled.Length]);
    }

    [Fact]
    public void ResetUnlinksAndClearsTheRecords()
    {
        var (app, settings, sent) = Start("sync");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Sync));
        WaitFor(() => settings.History.Length == 10);
        Assert.True(app.IsConfigured);
        settings.ResetConfig();
        WaitFor(() => !app.IsConfigured && settings.History.Length == 0);
        Assert.Equal(new SyncLine(null, "—"), settings.SyncLine);
        Assert.Empty(settings.Bars);
        Assert.DoesNotContain("cancel_device_link", sent);
    }

    [Fact]
    public void ResetWhileRelinkingWaitsForCancellationAndClearsTheCode()
    {
        var (app, settings, sent) = Start("sync");
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        var cancelled = new TaskCompletionSource();
        fake.Respond = async (name, args) =>
        {
            var result = await respond(name, args);
            if (name == "cancel_device_link") await cancelled.Task;
            return result;
        };
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Sync));
        settings.StartRelink();
        WaitFor(() => settings.RelinkCode != null);
        settings.ResetConfig();
        Assert.Contains("cancel_device_link", sent);
        Assert.DoesNotContain("reset_config", sent);
        cancelled.SetResult();
        WaitFor(() => !app.IsConfigured);
        Assert.False(settings.Relinking);
        Assert.Null(settings.RelinkCode);
        Assert.Null(settings.RelinkError);
    }

    [Fact]
    public void TwoClicksWhileWaitingForApprovalRequestOnlyOneCode()
    {
        var (app, settings, sent) = Start("sync-unlinked");
        using var close = app;
        settings.StartRelink();
        settings.StartRelink();
        Assert.Equal(1, sent.Count(n => n == "start_device_link"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelThenReopenIgnoresALateCodeOrFailure(bool lateFailure)
    {
        var (app, settings, _) = Start("sync-unlinked");
        using var close = app;
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        var first = new TaskCompletionSource<JsonElement>();
        var cancelled = new TaskCompletionSource<JsonElement>();
        int starts = 0;
        fake.Respond = (name, args) => name switch
        {
            "start_device_link" when ++starts == 1 => first.Task,
            "cancel_device_link" => cancelled.Task,
            _ => respond(name, args)
        };

        var old = app.StartLinkAsync();
        settings.CancelRelink();
        app.PanelOpening();
        var next = app.StartLinkAsync();
        Assert.Equal(1, starts);
        using var empty = JsonDocument.Parse("null");
        cancelled.SetResult(empty.RootElement);
        await next;
        Assert.Equal("WDJB-MJHT", settings.RelinkCode);
        if (lateFailure) first.SetException(new BackendException(new("backend", "已取消")));
        else
        {
            using var stale = JsonDocument.Parse("""{"userCode":"OLD-CODE"}""");
            first.SetResult(stale.RootElement.Clone());
        }
        await old;
        Assert.True(app.Linking);
        Assert.Equal("WDJB-MJHT", app.LinkCode);
        Assert.Null(app.LinkError);
        fake.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("expired")));
        Assert.Equal("验证码已过期，请重新登录。", settings.RelinkError);
    }

    [Fact]
    public async Task ExpiryAlreadyQueuedForTheOldAttemptDoesNotEndTheNewOne()
    {
        var events = new QueuedEvents();
        var (app, settings, _) = Start("sync-unlinked", events);
        using var close = app;
        events.Deliver();
        await app.StartLinkAsync();
        var fake = (FakeBackend)app.Backend;
        fake.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("expired")));
        await app.CancelLinkAsync();
        settings.StartRelink();
        events.Deliver();
        Assert.True(app.Linking);
        Assert.Equal("WDJB-MJHT", app.LinkCode);
        Assert.Null(app.LinkError);
    }

    private sealed class QueuedEvents : SynchronizationContext
    {
        private readonly ConcurrentQueue<Action> queue = new();
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue(() => d(state));
        public void Deliver()
        {
            while (queue.TryDequeue(out var action)) action();
        }
    }

#if EXTERNAL_TEST
    [Fact]
    public async Task ExternalBuildCannotEditOrCheckFromEitherWindow()
    {
        var (app, settings, sent) = Start();
        using var close = app;
        Assert.False(settings.Status!.UpdatesAvailable);
        settings.SetUpdateChannel(UpdateChannel.Preview);
        settings.SetAutoCheckUpdates(false);
        await app.CheckUpdateAsync();
        ((FakeBackend)app.Backend).Publish(new BackendEvent.UpdateAvailable(new("0.8.2", "https://example.invalid")));
        await app.InstallUpdateAsync();
        Assert.DoesNotContain("update_setting", sent);
        Assert.DoesNotContain("check_for_update", sent);
        Assert.DoesNotContain("install_update", sent);
    }
#else
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdatePreferenceErrorClearsOnCheckOrClose(bool check)
    {
        var (app, settings, _) = Start();
        using var closeApp = app;
        using var closeSettings = settings;
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.About));
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        fake.Respond = (name, args) => name == "update_setting"
            ? Task.FromException<JsonElement>(new BackendException(new("backend", "无法保存设置")))
            : respond(name, args);

        settings.SetAutoCheckUpdates(false);
        Assert.Equal("更新偏好保存失败，请重试", settings.UpdatePreferenceError);

        if (check)
        {
            settings.CheckUpdate();
            Assert.Equal("已是最新版本", settings.UpdateMessage);
        }
        else
        {
            settings.Hidden();
        }
        Assert.Null(settings.UpdatePreferenceError);
    }

    [Fact]
    public async Task SwitchingChannelClearsBothOffersAndIgnoresTheOldCheckReply()
    {
        var (app, settings, sent) = Start();
        using var close = app;
        var fake = (FakeBackend)app.Backend;
        Assert.Null(app.UpdateChannelCaption);
        settings.SetAutoCheckUpdates(false);
        settings.SetUpdateChannel(UpdateChannel.Preview);
        Assert.Equal("同时接收公测版和正式版。", app.UpdateChannelCaption);
        Assert.False(settings.Settings!.AutoCheckUpdates);
        Assert.DoesNotContain("check_for_update", sent);
        fake.Publish(new BackendEvent.UpdateAvailable(new("0.8.2", "https://example.invalid/preview")));
        var old = new TaskCompletionSource<JsonElement>();
        var respond = fake.Respond!;
        fake.Respond = (name, args) => name == "check_for_update" ? old.Task : respond(name, args);
        var pending = app.CheckUpdateAsync();
        settings.SetUpdateChannel(UpdateChannel.Stable);
        Assert.Null(app.UpdateOffer);
        Assert.Null(settings.UpdateOffer);
        Assert.False(settings.CheckingUpdate);
        Assert.False(settings.Settings.AutoCheckUpdates);
        Assert.Equal("保留当前版本，等更新的正式版。", app.UpdateChannelCaption);
        old.SetException(new BackendException(new("backend", "预览更新清单暂不可用，请稍后重试")));
        await pending;
        Assert.Null(settings.UpdateMessage);
        await app.InstallUpdateAsync();
        Assert.DoesNotContain("install_update", sent);
        settings.SetUpdateChannel(UpdateChannel.Preview);
        await app.CheckUpdateAsync();
        Assert.Equal("预览更新清单暂不可用，请稍后重试", settings.UpdateMessage);
        fake.Respond = respond;
        await app.CheckUpdateAsync();
        Assert.Equal("已是最新版本", settings.UpdateMessage);
    }

    [Fact]
    public async Task UpdateOfferWithdrawalAndInstallRetryAreSharedAcrossWindows()
    {
        var (app, settings, sent) = Start();
        using var close = app;
        var fake = (FakeBackend)app.Backend;
        var respond = fake.Respond!;
        var install = new TaskCompletionSource<JsonElement>();
        int installs = 0;
        fake.Respond = (name, args) => name == "install_update" && ++installs == 1 ? install.Task : respond(name, args);
        var offer = new UpdateInfo("0.8.1", "https://example.invalid/update");
        fake.Publish(new BackendEvent.UpdateAvailable(offer));
        fake.Publish(new BackendEvent.UpdateCleared());
        await app.InstallUpdateAsync();
        Assert.Null(settings.UpdateOffer);
        Assert.Equal(0, installs);
        fake.Publish(new BackendEvent.UpdateAvailable(offer));
        Assert.Equal(("发现更新", (string?)null), app.PanelUpdateButton);
        var pending = app.InstallUpdateAsync();
        settings.InstallUpdate();
        Assert.Equal(UpdatePhase.Installing, settings.UpdatePhase);
        settings.SetUpdateChannel(UpdateChannel.Preview);
        Assert.Equal(UpdateChannel.Stable, settings.Settings!.UpdateChannel);
        Assert.DoesNotContain("update_setting", sent);
        Assert.Equal(1, installs);
        install.SetException(new BackendException(new("backend", "安装包校验失败")));
        await pending;
        Assert.Equal("更新失败：安装包校验失败", settings.UpdateMessage);
        Assert.Equal(("重试更新", "更新失败：安装包校验失败"), app.PanelUpdateButton);
        Assert.Equal(UpdatePhase.Failed, app.UpdatePhase);
        settings.InstallUpdate();
        Assert.Equal(("正在下载更新…", (string?)null), app.PanelUpdateButton);
        Assert.Equal(2, installs);
        Assert.DoesNotContain("check_for_update", sent);
    }
#endif

    [Fact]
    public void RelinkShowsTheCodeAndCancelForgetsIt()
    {
        var (_, settings, sent) = Start("sync-unlinked");
        settings.Shown(new SettingsDestination.OnPage(SettingsPage.Sync));
        settings.StartRelink();
        WaitFor(() => settings.RelinkCode == "WDJB-MJHT");
        Assert.True(settings.Relinking);
        settings.CancelRelink();
        Assert.False(settings.Relinking);
        Assert.Null(settings.RelinkCode);
        Assert.Contains("cancel_device_link", sent);
    }
}
