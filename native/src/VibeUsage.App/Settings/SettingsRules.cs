using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using VibeUsage.App.Panel;
using VibeUsage.App.State;
using VibeUsage.Backend;
using D = VibeUsage.Display;

namespace VibeUsage.App.Settings;

/// <summary>
/// The five sidebar pages, in the maintainer's order (Mac <c>SettingsPage</c>,
/// 2026-11-19: 「常规、订阅配额、数据同步、数据目录（高级）、关于」, 常规 later
/// renamed 通用).
/// </summary>
public enum SettingsPage { General, Quotas, Sync, Directories, About }

/// <summary>
/// Where an entry point wants the window to land (Mac <c>SettingsDestination</c>).
/// The panel's 「设置」 and the tray menu keep the last page; the gear and
/// 「去设置」 land on 订阅配额; the Cursor card's sign-in line lands on
/// 订阅配额 with the Cursor row flashing and open on its sign-in.
/// </summary>
public abstract record SettingsDestination
{
    public sealed record LastPage : SettingsDestination;
    public sealed record Quotas(Provider? Focus = null, bool SignIn = false) : SettingsDestination;
    /// <summary>A given page (the CI scenes start the window on one).</summary>
    public sealed record OnPage(SettingsPage Page) : SettingsDestination;

    public static readonly SettingsDestination Last = new LastPage();
}

public enum StatusKind { Ok, Warning, Error, None }

public enum CursorActionKind { Start, Cancel, Logout }

public sealed record CursorAction(string Label, CursorActionKind Kind);

public enum CursorPhase { SignedOut, Waiting, SignedIn, Expired }

/// <summary>
/// The Cursor row's sign-in line: where it stands on the left, its buttons
/// on the right (Mac <c>CursorLoginBlock</c>, words from the Tauri
/// <c>lib/cursorLogin.ts</c>, the same as macOS character for character).
/// </summary>
public sealed record CursorRow(CursorPhase Phase, string? Text, IReadOnlyList<CursorAction> Actions, string? Error);

/// <summary>The 数据同步 page's 同步 line (Mac <c>SettingsSyncSummary.Line</c>).</summary>
public sealed record SyncLine(StatusKind? Kind, string Text, bool Spinning = false);

/// <summary>
/// The Settings window's rules, ported from Mac <c>SettingsModel.swift</c>
/// (pages, entry points, the 订阅配额 状态 column, the 同步 line and the ten
/// bars, reordering) with the Windows reasons of the Tauri settings rewrite
/// (<c>quotaProducts.ts</c>, <c>cursorLogin.ts</c>). Pure, so every rule is
/// unit-tested on macOS too.
/// </summary>
public static class SettingsRules
{
    public static readonly SettingsPage[] Pages = [SettingsPage.General, SettingsPage.Quotas, SettingsPage.Sync, SettingsPage.Directories, SettingsPage.About];

    public static string Title(SettingsPage page) => page switch
    {
        SettingsPage.General => "通用",
        SettingsPage.Quotas => "订阅配额",
        SettingsPage.Sync => "数据同步",
        SettingsPage.Directories => "数据目录",
        _ => "关于",
    };

    /// <summary>The page's name in logs and test switches.</summary>
    public static string Key(SettingsPage page) => page switch
    {
        SettingsPage.General => "general",
        SettingsPage.Quotas => "quotas",
        SettingsPage.Sync => "sync",
        SettingsPage.Directories => "directories",
        _ => "about",
    };

    public static SettingsPage? ParsePage(string? key) => Pages.Cast<SettingsPage?>().FirstOrDefault(p => Key(p!.Value) == key);

    // -- entry points -------------------------------------------------------------------------

    /// <summary>
    /// Arriving at a row from the panel opens it only while its configuration
    /// stands between the user and a card: ZCode without a key, Cursor while it
    /// needs a sign-in. Turning a switch on does not open it (Mac
    /// <c>SettingsNavigation.opensConfiguration</c>).
    /// </summary>
    public static bool OpensConfiguration(Provider provider, bool zCodeKeyConfigured, bool cursorNeedsSignIn) => provider switch
    {
        Provider.ZCode => !zCodeKeyConfigured,
        Provider.Cursor => cursorNeedsSignIn,
        _ => false,
    };

    /// <summary>The Cursor row has something to open: the CLI offers the sign-in, or one is kept (Mac <c>CursorLogin.isAvailable</c>).</summary>
    public static bool CursorConfigurable(CursorLogin? login) =>
        login != null && (login.Supported == true || Phase(login) != CursorPhase.SignedOut);

    /// <summary>An ended sign-in, or none while the Cursor card asks for one (Mac <c>AppState.cursorSignInNeeded</c>).</summary>
    public static bool CursorSignInNeeded(CursorLogin? login, Quota? cursorSnapshot)
    {
        if (!CursorConfigurable(login)) return false;
        return Phase(login!) switch
        {
            CursorPhase.Expired => true,
            CursorPhase.SignedOut => cursorSnapshot?.SignIn != null,
            _ => false,
        };
    }

    // -- 订阅配额 ---------------------------------------------------------------------------------

    /// <summary>
    /// The table's order: the stored order (products missing from it after
    /// it), enabled products first, the rest after them (Mac
    /// <c>AppState.quotaTabOrder</c>).
    /// </summary>
    public static Provider[] TabOrder(IReadOnlyList<Provider> catalog, IReadOnlyCollection<Provider> selected, IReadOnlyList<Provider> stored)
    {
        var order = stored.Count == 0 ? catalog : stored;
        var listed = order.Where(catalog.Contains).Concat(catalog.Where(p => !order.Contains(p))).Distinct().ToList();
        return listed.Where(selected.Contains).Concat(listed.Where(p => !selected.Contains(p))).ToArray();
    }

    /// <summary>
    /// <paramref name="provider"/> dropped before <paramref name="before"/>, or
    /// at the end of its own group when null (Mac <c>moveQuotaProduct</c>).
    /// Null when nothing changes.
    /// </summary>
    public static Provider[]? Move(IReadOnlyList<Provider> tabOrder, IReadOnlyCollection<Provider> selected, Provider provider, Provider? before)
    {
        if (provider == before) return null;
        var order = tabOrder.ToList();
        if (!order.Remove(provider)) return null;
        int to;
        if (before is { } target && order.IndexOf(target) is int i and >= 0) to = i;
        else
        {
            bool enabled = selected.Contains(provider);
            int last = order.FindLastIndex(p => selected.Contains(p) == enabled);
            to = last >= 0 ? last + 1 : order.Count;
        }
        order.Insert(to, provider);
        return order.SequenceEqual(tabOrder) ? null : order.ToArray();
    }

    /// <summary>
    /// Where a drop on <paramref name="row"/> goes (its lower half when
    /// <paramref name="dropAfter"/>): inside the dragged product's own group
    /// only, the result being <see cref="Move"/>'s <c>before</c> (Mac
    /// <c>QuotaReorder.target</c>). Null rejects the drop.
    /// </summary>
    public static (bool Ok, Provider? Before) DropTarget(Provider? dragged, Provider row, bool dropAfter,
        IReadOnlyList<Provider> enabled, IReadOnlyList<Provider> disabled)
    {
        if (dragged is not { } d) return (false, null);
        var group = enabled.Contains(row) ? enabled : disabled;
        int index = group.ToList().IndexOf(row);
        if (!group.Contains(d) || index < 0) return (false, null);
        if (!dropAfter) return (true, row);
        return (true, index + 1 < group.Count ? group[index + 1] : null);
    }

    /// <summary>
    /// The snapshot that replaces a row's usual status: enabled, not being
    /// read, and settled on anything but a plain ok (numbers kept while the
    /// egress check pauses still warn) (Mac <c>AppState.quotaWarningSnapshot</c>).
    /// </summary>
    public static Quota? WarningSnapshot(Provider provider, IReadOnlyCollection<Provider> selected, QuotaCache? cache)
    {
        if (!selected.Contains(provider) || cache == null) return null;
        if (cache.Refreshing && (cache.Providers.Length == 0 || cache.Providers.Contains(provider))) return null;
        var snapshot = cache.Snapshots.FirstOrDefault(q => q.Provider == provider);
        if (snapshot == null) return null;
        bool pause = DisplayMapping.Failure(snapshot.LiveFailure?.Code) is { } f && IsNetworkPause(f);
        return snapshot.Status.Kind != "ok" || pause ? snapshot : null;
    }

    private static bool IsNetworkPause(D.Failure f) =>
        f is D.Failure.EgressRegionUnsupported or D.Failure.EgressUnconfirmed or D.Failure.ProxyNotDetected or D.Failure.ProxyUnsupported;

    /// <summary>
    /// The 状态 column (Mac <c>SettingsQuotaStatus.status</c>): what is
    /// missing for an enabled product that did not read, else local detection.
    /// Only a problem is coloured: amber needs the user, red is an error.
    /// </summary>
    public static (StatusKind Kind, string Text) QuotaStatus(QuotaProduct product, bool zCodeKeyConfigured,
        Quota? warning = null, bool cursorSignInEnded = false)
    {
        var provider = DisplayMapping.Provider(product.Provider);
        if (product.Availability == "pendingProtocol")
            return (product.IsDetected ? StatusKind.Ok : StatusKind.None, product.IsDetected ? "已检测 · 待接入" : "待接入");
        if (warning != null)
        {
            var failure = DisplayMapping.Failure(warning.LiveFailure?.Code);
            string? reason = failure is { } f ? FailureText(f, provider) : null;
            string? signIn = provider == D.Provider.Cursor && warning.SignIn is { } s
                ? s == "required" ? "需登录" : "已失效"
                : null;
            switch (warning.Status.Kind)
            {
                case "unauthorized":
                    if (signIn != null) return (StatusKind.Warning, signIn);
                    if (reason != null) return (StatusKind.Warning, reason);
                    if (provider == D.Provider.ZCode) return (StatusKind.Warning, zCodeKeyConfigured ? "Key 无效" : "需 Key");
                    return (StatusKind.Warning, provider == D.Provider.OpenCodeGo ? "需登录" : "已失效");
                case "retryableError":
                    return (StatusKind.Warning, reason ?? "失败");
                case "error":
                    return (StatusKind.Error, "出错");
                case "disabled":
                    return (StatusKind.Warning, "未启用");
                case "ok":
                    if (failure is { } p && IsNetworkPause(p)) return (StatusKind.Warning, "已暂停");
                    break;
                default:
                    if (signIn != null) return (StatusKind.Warning, signIn);
                    return (StatusKind.Warning, warning.EmptyReason switch
                    {
                        "notEntitled" => "未订阅",
                        "sessionWithoutPlanLimits" => provider == D.Provider.ClaudeCode ? "未用订阅登录" : "不适用",
                        "nonessentialTrafficDisabled" => "已禁止",
                        "limitReached" => "已用满",
                        "noWindow" => "无窗口",
                        "periodEnded" => "待更新",
                        "noLocalRecord" => "无记录",
                        _ => reason ?? (warning.FetchedAt == null ? "未读取" : "无数据"),
                    });
            }
        }
        if (provider == D.Provider.ZCode && product.Availability == "ready" && !zCodeKeyConfigured)
            return (StatusKind.Warning, "需 Key");
        if (provider == D.Provider.Cursor && cursorSignInEnded)
            return (StatusKind.Warning, "已失效");
        return product.IsDetected ? (StatusKind.Ok, "已检测") : (StatusKind.None, "未检测到");
    }

    /// <summary>A read failure in the 状态 column's few words (Mac <c>failureText</c>, Windows-only reasons from the Tauri app).</summary>
    public static string FailureText(D.Failure failure, D.Provider provider) => failure switch
    {
        D.Failure.CredentialsNotFound => provider == D.Provider.ZCode ? "需 Key" : "需登录",
        D.Failure.CredentialsRejected => provider == D.Provider.ZCode ? "Key 无效" : provider == D.Provider.Antigravity ? "需登录" : "已失效",
        D.Failure.CredentialsExpired => provider == D.Provider.OpenCodeGo ? "需打开" : "已失效",
        D.Failure.ProgramNotFound or D.Failure.ClaudeBinaryNotFound => "未安装",
        D.Failure.ProgramOutdated => "需升级",
        D.Failure.ClaudeBlockedByPolicy => "已禁止",
        D.Failure.EgressRegionUnsupported or D.Failure.EgressUnconfirmed or D.Failure.ProxyNotDetected or D.Failure.ProxyUnsupported => "已暂停",
        D.Failure.ClaudeTimedOut or D.Failure.CliTimedOut or D.Failure.EndpointTimedOut => "超时",
        D.Failure.EndpointUnreachable => "连不上",
        D.Failure.EndpointHttpStatus => "接口报错",
        D.Failure.EndpointUnrecognized or D.Failure.CliUnrecognizedOutput or D.Failure.DesktopRecordUnreadable => "数据异常",
        D.Failure.CredentialsUnreadable or D.Failure.LocalRecordUnreadable or D.Failure.CredentialStoreUnavailable => "读不了",
        D.Failure.CredentialsEncrypted => "不支持",
        D.Failure.LoginRefreshFailed => "续期失败",
        D.Failure.ProgramNoAnswer or D.Failure.ClaudeNoWindows or D.Failure.ClaudeNoResponse => "无响应",
        D.Failure.ClaudeLaunchFailed => "启动失败",
        D.Failure.CliRuntimeMissing => "缺 Node",
        D.Failure.CliFailed or D.Failure.CliSchemaMismatch or D.Failure.CliNoResult => "CLI 出错",
        D.Failure.DesktopRecordStale => "已过期",
        D.Failure.DesktopMultipleInstalls or D.Failure.DesktopMixedOrganizations => "不明确",
        _ => "失败",
    };

    public static bool ZCodeConfigured(CredentialStatus? status, ZCodeRegion region) =>
        status != null && (region == ZCodeRegion.BigModel ? status.BigModelConfigured : status.ZAiConfigured);

    public static readonly (ZCodeRegion Region, string Title, string KeyName)[] ZCodeRegions =
    [
        (ZCodeRegion.BigModel, "BigModel（国内）", "BigModel API Key"),
        (ZCodeRegion.ZAi, "Z.ai（海外）", "Z.ai API Key"),
    ];

    public static readonly (EgressMode Mode, string Title)[] EgressModes =
    [
        (EgressMode.Auto, "自动判断（推荐）"),
        (EgressMode.Pause, "暂停读取"),
        (EgressMode.Allow, "照常读取"),
    ];

    // -- Cursor ---------------------------------------------------------------------------------

    public const string CursorWaitingText = "请在浏览器里确认；如果 Cursor 让你去邮箱确认，点完邮件里的链接再回来";
    public const string CursorLogoutTitle = "退出 Cursor 登录？";
    public const string CursorLogoutMessage = "只删除 Vibe Usage 里的这份登录，Cursor 编辑器不受影响。";

    public static CursorPhase Phase(CursorLogin login) => login.State switch
    {
        "waiting" => CursorPhase.Waiting,
        "signedIn" => CursorPhase.SignedIn,
        "expired" => CursorPhase.Expired,
        _ => CursorPhase.SignedOut,
    };

    public static string CursorErrorText(string? error) => error switch
    {
        "timeout" => "5 分钟内没有确认，已取消登录",
        "network" => "连不上 Cursor，请检查网络和代理后重试",
        "proxy" => "无法按你的代理设置连接 Cursor，未发送任何请求",
        "badUrl" => "登录地址不对，已取消",
        "saveFailed" => "登录成功，但没能保存，请重试",
        "proxyChanged" => "代理设置变了，请重新登录",
        "runtime" => "没有可用的 Node.js 或 Bun",
        _ => "Cursor 没有完成登录，请重试",
    };

    /// <summary>
    /// What the Cursor row shows. Signing in needs a CLI that offers
    /// <c>login cursor</c>; a sign-in already kept can always be signed out
    /// of. An ended sign-in offers 退出 (nothing left to revoke) beside
    /// 重新登录, in the Mac order. No explanatory line (maintainer 2026-11-26).
    /// </summary>
    public static CursorRow Cursor(CursorLogin login)
    {
        bool offered = login.Supported == true;
        string? error = login.Error is { Length: > 0 } e ? CursorErrorText(e) : null;
        var phase = Phase(login);
        return phase switch
        {
            CursorPhase.Waiting => new(phase, CursorWaitingText, [new("取消", CursorActionKind.Cancel)], null),
            CursorPhase.SignedIn => new(phase, login.Email ?? "Cursor 账号", [new("退出", CursorActionKind.Logout)], error),
            CursorPhase.Expired => new(phase, "登录已失效",
                offered ? [new("退出", CursorActionKind.Logout), new("重新登录", CursorActionKind.Start)] : [new("退出", CursorActionKind.Logout)], error),
            _ => new(phase, offered ? "未登录" : null, offered ? [new("登录", CursorActionKind.Start)] : [], offered ? error : null),
        };
    }

    // -- 数据同步 ---------------------------------------------------------------------------------

    /// <summary>The 同步 row (Mac <c>SettingsSyncSummary.line</c>).</summary>
    public static SyncLine Sync(SyncState state, bool configured, DateTimeOffset? lastSync, DateTimeOffset now)
    {
        if (!configured) return new(null, "—");
        return state.Status switch
        {
            "syncing" => new(null, "同步中…", Spinning: true),
            "error" => new(StatusKind.Error, state.Message is { Length: > 0 } m ? m : "同步失败"),
            _ => lastSync is { } last ? new(StatusKind.Ok, "正常 · " + SyncLabel.Relative(last, now)) : new(StatusKind.Ok, "正常"),
        };
    }

    /// <summary>Red after a failed sync while an account is linked; nothing otherwise (Mac <c>sidebarDot</c>).</summary>
    public static bool SidebarDot(SyncState state, bool configured) => configured && state.Status == "error";

    /// <summary>One bar per recorded sync, oldest on the left; true is a success. The backend keeps the newest ten, newest first.</summary>
    public static bool[] Bars(IReadOnlyList<SyncRecord> records) =>
        records.Take(10).Reverse().Select(r => r.Outcome == "success").ToArray();

    public static string RelinkError(DeviceLinkState state) => state.Status switch
    {
        "denied" => "你拒绝了链接请求。",
        "expired" => "验证码已过期，请重新登录。",
        _ => "服务端返回未知错误：" + (state.Message ?? ""),
    };

    // -- 关于 ------------------------------------------------------------------------------------

    /// <summary>「0.8.0」, plus 「· 外测」 in builds that do not update themselves (external tests).</summary>
    public static string Version(AppStatus? status) =>
        status == null ? "" : status.UpdatesAvailable ? status.Version : status.Version + " · 外测";

    public const string CliRepository = "https://github.com/vibe-cafe/vibe-usage";
    public const string AppRepository = "https://github.com/vibe-cafe/vibe-usage-windows";

    /// <summary>The configured site's origin for the 链接 row; null unless it is http(s).</summary>
    public static string? SiteUrl(string? apiUrl) =>
        Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    // -- text --------------------------------------------------------------------------------------

    private static readonly Regex NumberRuns = new(@"[0-9][0-9.]*(?: \([0-9]+\))?", RegexOptions.CultureInvariant);

    /// <summary>
    /// A string cut into number and text runs; a number is digits and dots,
    /// with a following 「 (47)」, so 「0.8.1 (47)」 is one run (Mac
    /// <c>SettingsNumberText.runs</c>).
    /// </summary>
    public static IReadOnlyList<(string Text, bool IsNumber)> Runs(string text)
    {
        var result = new List<(string, bool)>();
        int at = 0;
        foreach (Match m in NumberRuns.Matches(text))
        {
            if (m.Index > at) result.Add((text[at..m.Index], false));
            result.Add((m.Value, true));
            at = m.Index + m.Length;
        }
        if (at < text.Length) result.Add((text[at..], false));
        return result;
    }

    /// <summary>
    /// The longest 「head…tail」 of <paramref name="text"/> whose width fits,
    /// the two ends as even as possible (Mac <c>.truncationMode(.middle)</c>:
    /// the folders that tell two sandboxes apart are at the end).
    /// </summary>
    public static string MiddleTruncate(string text, double maxWidth, Func<string, double> width)
    {
        if (width(text) <= maxWidth) return text;
        int lo = 0, hi = text.Length - 1;
        string best = "…";
        while (lo <= hi)
        {
            int keep = (lo + hi) / 2;
            int head = (keep + 1) / 2, tail = keep / 2;
            var candidate = text[..head] + "…" + text[^tail..];
            if (tail == 0) candidate = text[..head] + "…";
            if (width(candidate) <= maxWidth)
            {
                best = candidate;
                lo = keep + 1;
            }
            else hi = keep - 1;
        }
        return best;
    }
}
