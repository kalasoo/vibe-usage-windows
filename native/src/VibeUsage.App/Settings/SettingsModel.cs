using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;

namespace VibeUsage.App.Settings;

/// <summary>Where 「安装更新」 is.</summary>
public enum UpdatePhase { Idle, Installing, Failed }

/// <summary>
/// Everything the five pages edit, kept for the window's life so switching
/// pages never drops a re-link, a half-typed key or a copy result (Mac
/// <c>SettingsModel</c> + <c>SettingsNavigation</c>). The shared state —
/// account, settings, quotas, sync — is the app's (<see cref="AppModel"/>,
/// Mac <c>AppState</c>); this holds what belongs to the window.
///
/// Reads follow the page on screen, and every one that opening the window,
/// 数据同步 or 关于 needs is local (the account file, the settings, the sync
/// records, the login item, the latest update check's answer). Only pages
/// that need the CLI start it: 订阅配额 asks whether it offers the Cursor
/// sign-in (<c>settings_shown</c>, as the Mac page does when it appears) and
/// 数据目录 lists the extra directories. Collecting diagnostics, checking for
/// an update, links and everything else waits for a click.
/// </summary>
internal sealed class SettingsModel : IDisposable
{
    private readonly AppModel app;
    private readonly IBackend backend;
    private readonly List<IDisposable> watches = [];
    private bool started;
    private bool disposed;

    public SettingsModel(AppModel app)
    {
        this.app = app;
        backend = app.Backend;
    }

    public AppModel App => app;

    /// <summary>Something the window draws changed.</summary>
    public event Action? Changed;

    /// <summary>The page on screen; the window reopens on it for the rest of the session (Mac keeps it across launches).</summary>
    public SettingsPage Page { get; private set; } = SettingsPage.General;

    public bool Visible { get; private set; }

    // -- 通用 ---------------------------------------------------------------------------------------
    public bool? LaunchAtLogin { get; private set; }

    // -- 订阅配额 -----------------------------------------------------------------------------------
    public QuotaProduct[]? Products { get; private set; }
    public CredentialStatus? ZCodeStatus { get; private set; }
    public CursorLogin? Cursor { get; private set; }
    public HashSet<Provider> Expanded { get; } = [];
    /// <summary>The row to flash after arriving from the panel; <see cref="FlashRequest"/> changes on every arrival.</summary>
    public Provider? Flash { get; private set; }
    public int FlashRequest { get; private set; }
    public string ZCodeDraft { get; set; } = "";
    public bool ZCodeReplacing { get; private set; }
    public bool ZCodeBusy { get; private set; }
    public string? ZCodeError { get; private set; }
    public string? QuotaError { get; private set; }
    public string? CursorError { get; private set; }
    private SettingsDestination.Quotas? pendingFocus;
    private int cursorRevision;

    // -- 数据同步 -----------------------------------------------------------------------------------
    public SyncRecord[] History { get; private set; } = [];
    public bool Relinking { get; private set; }
    public string? RelinkCode { get; private set; }
    public string? RelinkError { get; private set; }

    // -- 数据目录 -----------------------------------------------------------------------------------
    public ExtraRoots? Roots { get; private set; }
    public bool RootsBusy { get; private set; }
    public string? RootsError { get; private set; }
    private Task<ExtraRoots>? pendingRootsRead;

    // -- 关于 ---------------------------------------------------------------------------------------
    public UpdateInfo? UpdateOffer { get; private set; }
    public bool CheckingUpdate { get; private set; }
    public string? UpdateMessage { get; private set; }
    public UpdatePhase UpdatePhase { get; private set; }
    public bool DiagnosticsBusy { get; private set; }
    /// <summary>What was collected and copied: the preview shows this same text.</summary>
    public string? DiagnosticsText { get; private set; }
    public bool DiagnosticsCopied { get; private set; }
    public string? DiagnosticsMessage { get; private set; }
    public string? ExportMessage { get; private set; }

    public AppStatus? Status => app.Status;
    public AppSettings? Settings => app.Settings;
    public bool IsConfigured => app.IsConfigured;

    /// <summary>Subscribes once, when the window first opens: Cursor sign-in, device link, the update offer, sync results.</summary>
    private async Task StartAsync()
    {
        if (started) return;
        started = true;
        watches.Add(backend.Subscribe(OnEvent));
        try
        {
            var updates = await backend.WatchUpdatesAsync(u => Set(() =>
            {
                if (UpdateOffer?.Version != u?.Version) UpdatePhase = UpdatePhase.Idle;
                UpdateOffer = u;
                if (u != null && !CheckingUpdate) UpdateMessage = null;
            }));
            if (disposed) updates.Dispose();
            else watches.Add(updates);
        }
        catch (Exception ex)
        {
            Failed("get_update_info", ex);
        }
    }

    private void OnEvent(BackendEvent e)
    {
        switch (e)
        {
            case BackendEvent.CursorLoginUpdated c:
                // A failed CLI capability check also publishes this event, with support still unknown.
                SetCursor(c.Value, checkFinished: true);
                break;
            case BackendEvent.CursorLoginChanged:
                if (Visible && Page == SettingsPage.Quotas) _ = ReadCursorAsync();
                break;
            case BackendEvent.DeviceLink link:
                if (!Relinking) break;
                Set(() =>
                {
                    Relinking = false;
                    RelinkCode = null;
                    RelinkError = link.Value.Status == "success" ? null : SettingsRules.RelinkError(link.Value);
                    ShellLog.Write("settings: relink finished");
                });
                if (link.Value.Status == "success") _ = app.ReloadStatusAsync();
                break;
            case BackendEvent.SyncChanged sync:
                // The run is recorded before its result is announced.
                if (sync.Value.Status != "syncing" && Visible && Page == SettingsPage.Sync) _ = ReadHistoryAsync();
                break;
        }
    }

    // -- window ---------------------------------------------------------------------------------

    /// <summary>
    /// The window came up: the account line is read again (local), and the
    /// entry point's page is shown with what it needs. The gear, 「去设置」
    /// and the Cursor sign-in line land on 订阅配额; the rest keep the last page.
    /// </summary>
    public void Shown(SettingsDestination destination)
    {
        Visible = true;
        if (destination is SettingsDestination.Quotas q)
        {
            Page = SettingsPage.Quotas;
            pendingFocus = q;
        }
        else if (destination is SettingsDestination.OnPage on) Page = on.Page;
        ShellLog.Write($"settings opened page={SettingsRules.Key(Page)}");
        _ = StartAsync();
        _ = app.ReloadStatusAsync();
        Load(Page);
        Changed?.Invoke();
    }

    /// <summary>
    /// Closing only hides the window. Like a new Mac settings window, the next
    /// opening starts with the rows collapsed and no half-typed key, copy
    /// result or message; a re-link in progress goes on.
    /// </summary>
    public void Hidden()
    {
        Visible = false;
        Expanded.Clear();
        Flash = null;
        pendingFocus = null;
        ZCodeDraft = "";
        ZCodeReplacing = false;
        ZCodeError = null;
        QuotaError = null;
        CursorError = null;
        RelinkError = null;
        DiagnosticsText = null;
        DiagnosticsCopied = false;
        DiagnosticsMessage = null;
        ExportMessage = null;
        if (!CheckingUpdate) UpdateMessage = null;
    }

    public void ShowPage(SettingsPage page)
    {
        if (page == Page) return;
        pendingFocus = null;
        Flash = null;
        Page = page;
        ShellLog.Write($"settings page {SettingsRules.Key(page)}");
        Load(page);
        Changed?.Invoke();
    }

    private void Load(SettingsPage page)
    {
        switch (page)
        {
            case SettingsPage.General:
                _ = ReadLaunchAtLoginAsync();
                break;
            case SettingsPage.Quotas:
                _ = LoadQuotasAsync();
                break;
            case SettingsPage.Sync:
                _ = ReadHistoryAsync();
                break;
            case SettingsPage.Directories:
                if (Roots == null && pendingRootsRead == null && !RootsBusy)
                {
                    RootsError = null;
                    _ = ReadRootsAsync();
                }
                break;
        }
    }

    // -- 通用 ---------------------------------------------------------------------------------------

    private async Task ReadLaunchAtLoginAsync()
    {
        try
        {
            var on = await backend.GetLaunchAtLoginAsync();
            Set(() => LaunchAtLogin = on);
        }
        catch (Exception ex)
        {
            Failed("get_launch_at_login", ex);
        }
    }

    public async void SetLaunchAtLogin(bool enabled)
    {
        Set(() => LaunchAtLogin = enabled);
        ShellLog.Write("settings: change launch at login");
        try
        {
            await backend.SetLaunchAtLoginAsync(enabled);
        }
        catch (Exception ex)
        {
            Failed("set_launch_at_login", ex);
        }
        await ReadLaunchAtLoginAsync();
    }

    public void SetShowCostInTray(bool value) => Update(SettingChange.ShowCostInTray(value), "change cost in tray");

    public void SetShowTokensInTray(bool value) => Update(SettingChange.ShowTokensInTray(value), "change tokens in tray");

    public void SetEgressMode(EgressMode mode) => Update(SettingChange.EgressMode(mode), "change egress mode");

    private async void Update(SettingChange change, string what)
    {
        ShellLog.Write("settings: " + what);
        try
        {
            await backend.UpdateSettingAsync(change);
        }
        catch (Exception ex)
        {
            Failed("update_setting", ex);
        }
    }

    // -- 订阅配额 -----------------------------------------------------------------------------------

    private async Task LoadQuotasAsync()
    {
        // Whether the CLI the app runs offers `login cursor` (the Cursor row's
        // sign-in appears once it does). The backend asks it in the background.
        bool checkFailed = false;
        try
        {
            await backend.SettingsShownAsync();
        }
        catch (Exception ex)
        {
            checkFailed = true;
            Failed("settings_shown", ex);
        }
        await Task.WhenAll(ReadProductsAsync(), ReadZCodeAsync(), ReadCursorAsync());
        if (pendingFocus?.Focus != null) Set(() => ApplyFocus(checkFailed));
    }

    private async Task ReadProductsAsync()
    {
        try
        {
            var products = await backend.GetQuotaProductsAsync();
            Set(() =>
            {
                Products = products;
                app.UpdateDetected(products);
            });
        }
        catch (Exception ex)
        {
            Failed("get_quota_products", ex);
        }
    }

    private async Task ReadZCodeAsync()
    {
        try
        {
            var status = await backend.GetZCodeCredentialStatusAsync();
            Set(() => ZCodeStatus = status);
        }
        catch (Exception ex)
        {
            Failed("get_zcode_credential_status", ex);
        }
    }

    private async Task ReadCursorAsync()
    {
        int revision = ++cursorRevision;
        try
        {
            var login = await backend.GetCursorLoginAsync();
            if (revision == cursorRevision) SetCursor(login);
        }
        catch (Exception ex)
        {
            Failed("get_cursor_login", ex);
        }
    }

    private void SetCursor(CursorLogin login, bool checkFinished = false)
    {
        cursorRevision++;
        Set(() =>
        {
            Cursor = login;
            if (pendingFocus?.Focus == Provider.Cursor) ApplyFocus(checkFinished);
        });
    }

    /// <summary>Arriving from the panel: the row flashes, and opens when its configuration is what stands between the user and a card.</summary>
    private void ApplyFocus(bool cursorCheckFinished)
    {
        if (pendingFocus is not { Focus: { } provider } focus) return;
        if (provider == Provider.Cursor && focus.SignIn && !cursorCheckFinished && Cursor?.Supported == null && !SettingsRules.CursorConfigurable(Cursor))
            return;
        pendingFocus = null;
        var cursorSnapshot = app.Quotas?.Snapshots.FirstOrDefault(q => q.Provider == Provider.Cursor);
        bool cursorNeeds = SettingsRules.CursorConfigurable(Cursor) && (focus.SignIn || SettingsRules.CursorSignInNeeded(Cursor, cursorSnapshot));
        if (SettingsRules.OpensConfiguration(provider, ZCodeConfigured, cursorNeeds)) Expanded.Add(provider);
        Flash = provider;
        FlashRequest++;
    }

    public ZCodeRegion Region => Settings?.ZCodeQuotaRegion ?? ZCodeRegion.BigModel;

    public bool ZCodeConfigured => SettingsRules.ZCodeConfigured(ZCodeStatus, Region);

    /// <summary>Every product in the table's order: enabled first, the rest after them.</summary>
    public Provider[] TabOrder
    {
        get
        {
            var catalog = Products?.Select(p => p.Provider).ToArray() ?? [];
            return SettingsRules.TabOrder(catalog, Selected, Settings?.QuotaProductOrder ?? []);
        }
    }

    public IReadOnlyList<Provider> Selected => Settings?.SelectedQuotaProductIds ?? [];

    public bool IsSelected(Provider p) => Selected.Contains(p);

    public (StatusKind Kind, string Text) ProductStatus(QuotaProduct product) => SettingsRules.QuotaStatus(product, ZCodeConfigured,
        SettingsRules.WarningSnapshot(product.Provider, Selected, app.Quotas),
        product.Provider == Provider.Cursor && Cursor != null && SettingsRules.Phase(Cursor) == CursorPhase.Expired);

    /// <summary>ZCode's key; Cursor's sign-in once the CLI has it or one is kept.</summary>
    public bool Configurable(Provider p) => p == Provider.ZCode || p == Provider.Cursor && SettingsRules.CursorConfigurable(Cursor);

    public void ToggleExpanded(Provider p)
    {
        if (!Expanded.Remove(p)) Expanded.Add(p);
        Changed?.Invoke();
    }

    public async void SetSelected(Provider provider, bool selected)
    {
        ShellLog.Write("settings: toggle quota card");
        QuotaError = null;
        try
        {
            await backend.SetQuotaProductSelectedAsync(provider, selected);
        }
        catch (Exception ex)
        {
            Set(() => QuotaError = Message(ex));
            Failed("set_quota_product_selected", ex);
        }
    }

    /// <summary>「重新检测」: the local product catalogue again (no network).</summary>
    public async void Rediscover()
    {
        ShellLog.Write("settings: rediscover");
        await ReadProductsAsync();
    }

    /// <summary>A drop in the table: the panel's own order (<c>quotaProductOrder</c>), so the round buttons follow.</summary>
    public void Move(Provider provider, Provider? before)
    {
        var order = SettingsRules.Move(TabOrder, Selected, provider, before);
        if (order == null) return;
        Update(SettingChange.QuotaProductOrder(order), "reorder quota cards");
    }

    public async void SetRegion(ZCodeRegion region)
    {
        if (region == Region) return;
        ZCodeDraft = "";
        ZCodeError = null;
        ZCodeReplacing = false;
        Set(() => ZCodeBusy = true);
        ShellLog.Write("settings: change zcode region");
        try
        {
            await backend.SetZCodeQuotaRegionAsync(region);
        }
        catch (Exception ex)
        {
            Set(() => ZCodeError = Message(ex));
            Failed("set_zcode_quota_region", ex);
        }
        await ReadZCodeAsync();
        Set(() => ZCodeBusy = false);
    }

    public bool CanSaveZCodeKey => !ZCodeBusy && ZCodeDraft.Trim().Length > 0;

    /// <summary>Saving never turns the ZCode switch on (the backend's rule, as on the Mac).</summary>
    public async void SaveZCodeKey()
    {
        if (!CanSaveZCodeKey) return;
        var key = ZCodeDraft.Trim();
        Set(() => { ZCodeBusy = true; ZCodeError = null; });
        ShellLog.Write("settings: zcode key save");
        try
        {
            await backend.SetZCodeApiKeyAsync(Region, key);
            ZCodeDraft = "";
            ZCodeReplacing = false;
        }
        catch (Exception ex)
        {
            Set(() => ZCodeError = Message(ex));
            Failed("set_zcode_api_key", ex);
        }
        await ReadZCodeAsync();
        Set(() => ZCodeBusy = false);
    }

    /// <summary>Removing the key also turns the ZCode switch off (backend).</summary>
    public async void RemoveZCodeKey()
    {
        Set(() => { ZCodeBusy = true; ZCodeError = null; });
        ShellLog.Write("settings: zcode key remove");
        try
        {
            await backend.SetZCodeApiKeyAsync(Region, null);
            ZCodeDraft = "";
            ZCodeReplacing = false;
        }
        catch (Exception ex)
        {
            Set(() => ZCodeError = Message(ex));
            Failed("set_zcode_api_key", ex);
        }
        await ReadZCodeAsync();
        Set(() => ZCodeBusy = false);
    }

    public bool ShowsSavedZCodeKey => ZCodeConfigured && !ZCodeReplacing;

    public void BeginReplacingZCodeKey()
    {
        ZCodeDraft = "";
        ZCodeError = null;
        ZCodeReplacing = true;
        Changed?.Invoke();
    }

    public void CancelReplacingZCodeKey()
    {
        ZCodeDraft = "";
        ZCodeError = null;
        ZCodeReplacing = false;
        Changed?.Invoke();
    }

    public async void CursorAct(CursorActionKind kind)
    {
        CursorError = null;
        ShellLog.Write($"settings: cursor {kind}");
        try
        {
            var next = kind switch
            {
                CursorActionKind.Start => await backend.StartCursorLoginAsync(),
                CursorActionKind.Cancel => await backend.CancelCursorLoginAsync(),
                _ => await backend.LogoutCursorAsync(),
            };
            SetCursor(next);
        }
        catch (Exception ex)
        {
            Set(() => CursorError = Message(ex));
            Failed("cursor login", ex);
        }
    }

    // -- 数据同步 -----------------------------------------------------------------------------------

    private async Task ReadHistoryAsync()
    {
        try
        {
            var records = await backend.GetSyncHistoryAsync();
            Set(() => History = records);
            ShellLog.Write("settings: sync records loaded");
        }
        catch (Exception ex)
        {
            Failed("get_sync_history", ex);
        }
    }

    /// <summary>「链接」 / 「重新链接」: the backend asks the server for a code and opens the browser; the result comes as an event.</summary>
    public async void StartRelink()
    {
        Set(() => { RelinkError = null; RelinkCode = null; Relinking = true; });
        ShellLog.Write("settings: relink start");
        try
        {
            var code = await backend.StartDeviceLinkAsync();
            Set(() => { if (Relinking) RelinkCode = code.UserCode; });
        }
        catch (Exception ex)
        {
            Set(() =>
            {
                if (!Relinking) return;
                Relinking = false;
                RelinkError = "无法连接服务端：" + Message(ex);
            });
            Failed("start_device_link", ex);
        }
    }

    public async void CancelRelink()
    {
        ClearRelink();
        ShellLog.Write("settings: relink cancel");
        try
        {
            await backend.CancelDeviceLinkAsync();
        }
        catch (Exception ex)
        {
            Failed("cancel_device_link", ex);
        }
    }

    private void ClearRelink() => Set(() =>
    {
        Relinking = false;
        RelinkCode = null;
        RelinkError = null;
    });

    public async void ResetConfig()
    {
        ShellLog.Write("settings: reset");
        try
        {
            if (Relinking)
            {
                await backend.CancelDeviceLinkAsync();
                ClearRelink();
            }
            await backend.ResetConfigAsync();
            Set(() =>
            {
                pendingRootsRead = null;
                Roots = null;
                RootsError = null;
                RelinkError = null;
            });
        }
        catch (Exception ex)
        {
            Failed("reset_config", ex);
        }
        await app.ReloadStatusAsync();
        await ReadHistoryAsync();
    }

    public SyncLine SyncLine => SettingsRules.Sync(app.Sync, IsConfigured, app.LastSuccessfulSync, app.Now);

    public bool[] Bars => IsConfigured ? SettingsRules.Bars(History) : [];

    public bool SidebarDot => SettingsRules.SidebarDot(app.Sync, IsConfigured);

    // -- 数据目录 -----------------------------------------------------------------------------------

    private async Task<bool> ReadRootsAsync()
    {
        var read = pendingRootsRead ??= backend.GetExtraRootsAsync();
        ExtraRoots? roots = null;
        string? error = null;
        try
        {
            roots = await read;
        }
        catch (Exception ex)
        {
            error = Message(ex);
            Failed("get_extra_roots", ex);
        }
        // Reset may have discarded this listing while the CLI was running.
        if (pendingRootsRead != read) return false;
        pendingRootsRead = null;
        Set(() => { Roots = roots; RootsError = error; });
        return roots != null;
    }

    public static readonly (RootSource Source, string Name, Provider Provider)[] RootSources =
    [
        (RootSource.Codex, "Codex", Provider.Codex),
        (RootSource.Grok, "Grok", Provider.Grok),
        (RootSource.Antigravity, "Antigravity / AGY", Provider.Antigravity),
    ];

    public string[] RootsOf(RootSource source) => source switch
    {
        RootSource.Codex => Roots?.Codex ?? [],
        RootSource.Grok => Roots?.Grok ?? [],
        _ => Roots?.Antigravity ?? [],
    };

    /// <summary>Adding or removing a directory, then a sync so its data comes in (Mac does the same).</summary>
    public async void EditRoot(RootSource source, string path, bool add)
    {
        Set(() => { RootsBusy = true; RootsError = null; });
        ShellLog.Write($"settings: {(add ? "add" : "remove")} {source} directory");
        try
        {
            // Finish the initial listing before the edit so its older paths cannot replace the new ones.
            if (pendingRootsRead != null) await ReadRootsAsync();
            if (add) await backend.AddExtraRootAsync(source, path);
            else await backend.RemoveExtraRootAsync(source, path);
            if (await ReadRootsAsync()) await backend.TriggerSyncAsync();
        }
        catch (Exception ex)
        {
            Set(() => RootsError = Message(ex));
            Failed(add ? "add_extra_root" : "remove_extra_root", ex);
        }
        Set(() => RootsBusy = false);
    }

    // -- 关于 ---------------------------------------------------------------------------------------

    /// <summary>「检查更新…」: GitHub's latest.json, only when clicked. A recheck can also withdraw an offer.</summary>
    public async void CheckUpdate()
    {
        Set(() => { CheckingUpdate = true; UpdateMessage = "检查中…"; });
        ShellLog.Write("settings: check for update");
        try
        {
            var info = await backend.CheckForUpdateAsync();
            Set(() =>
            {
                UpdateOffer = info;
                UpdateMessage = info == null ? "已是最新版本" : null;
            });
        }
        catch (Exception ex)
        {
            Set(() => UpdateMessage = "检查失败：" + Message(ex));
            Failed("check_for_update", ex);
        }
        Set(() => CheckingUpdate = false);
    }

    /// <summary>「安装更新」: downloads, checks and starts the installer, which closes the app; a failure stays on the row.</summary>
    public async void InstallUpdate()
    {
        if (UpdatePhase == UpdatePhase.Installing) return;
        Set(() => { UpdatePhase = UpdatePhase.Installing; UpdateMessage = null; });
        ShellLog.Write("settings: install update");
        try
        {
            await backend.InstallUpdateAsync();
        }
        catch (Exception ex)
        {
            Set(() => { UpdatePhase = UpdatePhase.Failed; UpdateMessage = "更新失败：" + Message(ex); });
            Failed("install_update", ex);
        }
    }

    /// <summary>
    /// 「复制诊断信息」: collected once per click (only then), copied, and the
    /// same text shown underneath — what is previewed is what was copied.
    /// </summary>
    public async void CollectDiagnostics(Func<string, bool> copy)
    {
        if (DiagnosticsBusy) return;
        Set(() => { DiagnosticsBusy = true; DiagnosticsMessage = null; DiagnosticsCopied = false; });
        ShellLog.Write("settings: diagnostics collecting");
        try
        {
            var text = await backend.CollectDiagnosticsAsync();
            bool copied = copy(text);
            Set(() =>
            {
                DiagnosticsText = text;
                DiagnosticsCopied = copied;
                if (!copied) DiagnosticsMessage = "复制失败，请手动复制下面的内容";
            });
            ShellLog.Write("settings: diagnostics collected");
        }
        catch (Exception ex)
        {
            Set(() => DiagnosticsMessage = "收集失败：" + Message(ex));
            Failed("collect_diagnostics", ex);
        }
        Set(() => DiagnosticsBusy = false);
    }

    public async void ExportTestDiagnostics(string destination)
    {
        Set(() => ExportMessage = null);
        try
        {
            await backend.ExportTestDiagnosticsAsync(destination);
            Set(() => ExportMessage = "诊断日志已导出");
        }
        catch (Exception ex)
        {
            Set(() => ExportMessage = "导出失败：" + Message(ex));
            Failed("export_test_diagnostics", ex);
        }
    }

    /// <summary>A link of the 关于 page: the backend checks the address and hands it to the default browser.</summary>
    public async void OpenLink(string url, string what)
    {
        ShellLog.Write("settings: open link " + what);
        try
        {
            await backend.OpenExternalAsync(url);
        }
        catch (Exception ex)
        {
            Failed("open_external", ex);
        }
    }

    // -- helpers --------------------------------------------------------------------------------

    private void Set(Action change)
    {
        if (disposed) return;
        change();
        Changed?.Invoke();
    }

    /// <summary>The backend's reason, for the screen only (it may name a local path; the log keeps the code).</summary>
    private static string Message(Exception ex) => ex is BackendException b ? b.Message : "出错了，请重试";

    private static void Failed(string what, Exception ex) =>
        ShellLog.Write($"settings {what} failed: {(ex is BackendException b ? b.Code : ex.GetType().Name)}");

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var w in watches) w.Dispose();
        watches.Clear();
    }
}
