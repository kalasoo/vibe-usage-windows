using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace VibeUsage.App.State;

/// <summary>
/// One state of the settings window for the CI screenshots, named after the
/// Mac Settings renderer's state (<c>SettingsRenderTests.swift</c>, the
/// 「modern-」 images) so the two can be put side by side; the height is the
/// Mac render's. <c>win-*</c> states are the Windows ones the Mac does not
/// draw. Made-up data only: no account, no network, no credentials.
/// </summary>
public sealed record DemoSettingsScene(string Id, string Title, string Page, double Height = 460)
{
    public string[] Selected { get; init; } = ["claudeCode", "codex", "cursor", "grok"];
    public string[] Order { get; init; } = ["claudeCode", "codex", "cursor", "grok", "antigravity", "kimi-code", "zcode", "opencode-go"];
    public string[] NotDetected { get; init; } = ["opencode-go"];
    public bool ZCodeKey { get; init; }
    /// <summary>The Cursor sign-in kept by the app: signedOut, waiting, signedIn or expired.</summary>
    public string Cursor { get; init; } = "signedOut";
    public string? CursorError { get; init; }
    public bool CursorSupported { get; init; } = true;
    /// <summary>Rows open on arrival (ZCode, Cursor).</summary>
    public string[] Expanded { get; init; } = [];
    /// <summary>The Mac's 「quotas-status」 readings: needs-login, ended sign-in, paused, timeout, error.</summary>
    public bool Warnings { get; init; }
    public bool MenuOpen { get; init; }
    public bool Linked { get; init; } = true;
    public bool Relinking { get; init; }
    public string SyncStatus { get; init; } = "success";
    public string? SyncMessage { get; init; }
    /// <summary>How many of the ten recorded syncs (the newest ones) failed.</summary>
    public int Failures { get; init; }
    public Dictionary<string, string[]> Roots { get; init; } = [];
    public string? RootsError { get; init; }
    /// <summary>「复制诊断信息」 clicked once the page is up (the preview is the collected text).</summary>
    public bool Copied { get; init; }
    /// <summary>A test build: 「导出诊断日志」 is on 关于 (the Mac renders from a Debug build, which has it).</summary>
    public bool TestBuild { get; init; }
    /// <summary>Opened from the panel's Cursor sign-in line and focused on the Cursor row.</summary>
    public bool FromCursorSignIn { get; init; }
}

public static class DemoSettings
{
    private const string Home = @"C:\Users\demo";

    public static DemoSettingsScene? Find(string id) => All.FirstOrDefault(s => s.Id == id);

    public static readonly DemoSettingsScene[] All =
    [
        // 通用 (Mac 138a)
        new("general", "通用", "general"),
        // 订阅配额 (Mac 138b, 140)
        new("quotas", "订阅配额", "quotas", 560),
        new("quotas-zcode", "ZCode 展开：区域和 Key", "quotas", 600) { Expanded = ["zcode"] },
        new("quotas-zcode-saved", "ZCode：Key 已保存", "quotas", 600) { Expanded = ["zcode"], ZCodeKey = true },
        new("quotas-cursor", "Cursor 展开：未登录", "quotas", 600) { Expanded = ["cursor"] },
        new("quotas-cursor-waiting", "Cursor：等浏览器里确认", "quotas", 620) { Expanded = ["cursor"], Cursor = "waiting" },
        new("quotas-cursor-signed-in", "Cursor：已登录", "quotas", 600) { Expanded = ["cursor"], Cursor = "signedIn" },
        new("quotas-cursor-expired", "Cursor：登录已失效", "quotas", 600) { Expanded = ["cursor"], Cursor = "expired" },
        new("quotas-cursor-failed", "Cursor：登录没完成", "quotas", 620) { Expanded = ["cursor"], CursorError = "timeout" },
        new("quotas-menu", "没检测到代理时：菜单打开", "quotas", 660) { MenuOpen = true },
        new("quotas-all-on", "八家全开", "quotas", 560)
        {
            Selected = ["claudeCode", "codex", "cursor", "grok", "antigravity", "kimi-code", "zcode", "opencode-go"], ZCodeKey = true,
        },
        new("quotas-status", "状态列：要留意的几种", "quotas", 560)
        {
            Selected = ["claudeCode", "codex", "cursor", "grok", "antigravity", "kimi-code"], Warnings = true,
        },
        new("win-quotas-from-cursor-card", "从面板的 Cursor 登录行进来", "quotas", 600) { FromCursorSignIn = true },
        // 数据同步 (Mac 138c, 141)
        new("sync", "数据同步", "sync"),
        new("sync-unlinked", "没链接", "sync") { Linked = false },
        new("sync-relinking", "重新链接：等浏览器里确认", "sync") { Relinking = true },
        new("sync-syncing", "同步中", "sync") { SyncStatus = "syncing" },
        new("sync-error", "同步出错", "sync") { SyncStatus = "error", SyncMessage = "API Key 无效，请重新配置", Failures = 2 },
        // 数据目录 (Mac 138d, 142)
        new("directories", "数据目录", "directories") { Roots = new() { ["codex"] = [Home + @"\work\sandbox-a\.codex"] } },
        new("directories-roots", "隔离目录：长路径", "directories", 520)
        {
            Roots = new()
            {
                ["codex"] = [Home + @"\work\sandbox-a\.codex", Home + @"\AppData\Roaming\agents\workspace-0042\sandbox\profile-3\.codex"],
                ["grok"] = [Home + @"\work\sandbox-a\.grok"],
            },
        },
        new("directories-roots-error", "隔离目录：CLI 出错", "directories")
        {
            Roots = new() { ["codex"] = [Home + @"\work\sandbox-a\.codex"] }, RootsError = "CLI 配置操作超时",
        },
        // 关于 (Mac 138e, 143)
        new("about", "关于", "about", 620) { TestBuild = true },
        new("about-copied", "关于：已复制诊断信息", "about", 760) { TestBuild = true, Copied = true },
    ];

    /// <summary>The ten recorded syncs, newest first; the newest <paramref name="failures"/> failed.</summary>
    public static JsonArray History(DateTimeOffset now, int failures) => new(Enumerable.Range(0, 10).Select(i =>
    {
        bool failed = i < failures;
        var record = new JsonObject
        {
            ["startedAt"] = now.AddMinutes(-26 - 30 * i).ToUnixTimeMilliseconds(),
            ["trigger"] = "scheduled",
            ["outcome"] = failed ? "failed" : "success",
            ["durationMs"] = 4000,
        };
        if (failed) record["reason"] = new JsonObject { ["code"] = "keyRejected" };
        return (JsonNode)record;
    }).ToArray());

    /// <summary>A made-up report in the native backend's format (services/diagnostics.rs <c>text</c>).</summary>
    public const string Diagnostics =
        "Vibe Usage 原生版诊断报告 v1 · 2026-11-29 15:42:00\n" +
        "Windows 11 24H2（build 26100）· x64 · App 0.8.0 正式版 · App 内置 Node 22.23.1\n" +
        "CLI 启动器已就绪 · 本机缓存 0.14.11\n" +
        "账号已配置 Key · 最近一次同步未被服务器拒绝\n" +
        "系统代理 本机地址 · PAC 无 · 系统代理交给同步 有\n" +
        "订阅配额 Claude 正常 · Codex 正常 · Cursor 正常 · Grok 正常\n" +
        "最近同步 10 次 · 成功 10 次";

    /// <summary>The Mac's 「quotas-status」 readings in the Windows backend's shape.</summary>
    public static IEnumerable<JsonObject> Warnings(DemoReadings r)
    {
        yield return r.Empty("codex", status: "unauthorized");
        var cursor = r.Empty("cursor");
        cursor["signIn"] = "expired";
        yield return cursor;
        var grok = r.Snapshot("grok", null, r.Window(88, 168, 71));
        grok["liveFailure"] = new JsonObject { ["code"] = "egressRegionUnsupported", ["region"] = "CN" };
        yield return grok;
        yield return r.Empty("antigravity", status: "retryableError", failure: "cliTimedOut");
        yield return r.Empty("kimi-code", status: "error");
    }
}

/// <summary>The backend's provider for a contract id (「claudeCode」, 「kimi-code」).</summary>
public static class DemoProviders
{
    public static VibeUsage.Backend.Provider Backend(string id) => id switch
    {
        "codex" => VibeUsage.Backend.Provider.Codex,
        "claudeCode" => VibeUsage.Backend.Provider.ClaudeCode,
        "cursor" => VibeUsage.Backend.Provider.Cursor,
        "kimi-code" => VibeUsage.Backend.Provider.KimiCode,
        "grok" => VibeUsage.Backend.Provider.Grok,
        "opencode-go" => VibeUsage.Backend.Provider.OpenCodeGo,
        "zcode" => VibeUsage.Backend.Provider.ZCode,
        _ => VibeUsage.Backend.Provider.Antigravity,
    };
}
