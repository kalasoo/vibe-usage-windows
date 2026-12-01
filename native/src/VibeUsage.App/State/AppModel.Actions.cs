using System;
using System.Threading.Tasks;
using VibeUsage.App.Settings;
using VibeUsage.App.Shell;
using VibeUsage.Backend;

namespace VibeUsage.App.State;

internal sealed partial class AppModel
{
    // Each attempt owns its event subscription. The ABI drops queued deliveries
    // to a detached subscription; Rust drops poll results after cancellation.
    private IDisposable? linkAttempt;
    private Task<bool> cancellingLink = Task.FromResult(true);
    public bool Linking => linkAttempt != null;
    public string? LinkCode { get; private set; }
    public string? LinkError { get; private set; }

    public async Task StartLinkAsync()
    {
        if (Linking || disposed) return;
        // Wait for Rust to invalidate the previous poll before subscribing again.
        if (!cancellingLink.IsCompleted && !await cancellingLink) return;
        if (Linking || disposed) return;
        IDisposable? attempt = null;
        attempt = backend.Subscribe(e =>
        {
            if (linkAttempt != attempt || e is not BackendEvent.DeviceLink link) return;
            EndLink(link.Value.Status == "success" ? null : SettingsRules.RelinkError(link.Value));
            if (link.Value.Status == "success") _ = ReadAfterLinkAsync();
        });
        linkAttempt = attempt;
        Set(() => { LinkCode = null; LinkError = null; });
        try
        {
            var code = await backend.StartDeviceLinkAsync();
            if (linkAttempt == attempt) Set(() => LinkCode = code.UserCode);
        }
        catch (Exception ex)
        {
            if (linkAttempt == attempt) EndLink("无法连接服务端：" + ActionError(ex));
        }
    }

    private async Task ReadAfterLinkAsync()
    {
        await ReloadStatusAsync();
        if (!disposed && IsConfigured) ReadUsage(SelectionRead());
    }

    private void EndLink(string? error)
    {
        linkAttempt?.Dispose();
        linkAttempt = null;
        Set(() => { LinkCode = null; LinkError = error; });
    }

    public Task<bool> CancelLinkAsync()
    {
        if (Linking)
        {
            EndLink(null);
            cancellingLink = CancelAsync();
        }
        else if (cancellingLink.IsCompleted) return Task.FromResult(true);
        return cancellingLink;
    }

    private async Task<bool> CancelAsync()
    {
        try
        {
            await backend.CancelDeviceLinkAsync();
            return true;
        }
        catch (Exception ex)
        {
            EndLink("取消失败：" + ActionError(ex));
            return false;
        }
    }

    public UpdateInfo? UpdateOffer { get; private set; }
    public bool CheckingUpdate { get; private set; }
    private int updateChannelRevision;
    private bool switchedBackToStable;
    public string? UpdateChannelCaption => Settings?.UpdateChannel == UpdateChannel.Preview
        ? "同时接收公测版和正式版。" : switchedBackToStable ? "保留当前版本，等更新的正式版。" : null;
    public string? UpdateCheckMessage { get; private set; }
    public string? InstallError { get; private set; }
    public UpdatePhase UpdatePhase { get; private set; }
    public (string Label, string? ToolTip) PanelUpdateButton => UpdatePhase switch
    {
        UpdatePhase.Failed => ("重试更新", InstallError),
        UpdatePhase.Installing => ("正在下载更新…", null),
        _ => ("发现更新", null),
    };

    private void ReceiveOffer(UpdateInfo? offer)
    {
        if (UpdatePhase != UpdatePhase.Installing && UpdateOffer?.Version != offer?.Version)
        {
            UpdatePhase = UpdatePhase.Idle;
            InstallError = null;
        }
        UpdateOffer = offer;
        if (!CheckingUpdate && offer != null) UpdateCheckMessage = null;
    }

    public async Task CheckUpdateAsync()
    {
        if (CheckingUpdate || UpdatePhase == UpdatePhase.Installing || Status?.UpdatesAvailable != true) return;
        int revision = updateChannelRevision;
        Set(() => { CheckingUpdate = true; UpdateCheckMessage = "检查中…"; });
        ShellLog.Write("settings: check for update");
        try
        {
            var info = await backend.CheckForUpdateAsync();
            // The watch owns the offer. A late command reply must not undo a withdrawal.
            if (revision == updateChannelRevision)
                Set(() => UpdateCheckMessage = info == null ? "已是最新版本" : null);
        }
        catch (Exception ex)
        {
            if (revision == updateChannelRevision)
            {
                var error = ActionError(ex);
                Set(() => UpdateCheckMessage = error == "预览更新清单暂不可用，请稍后重试" ? error : "检查失败：" + error);
            }
        }
        finally { if (revision == updateChannelRevision) Set(() => CheckingUpdate = false); }
    }

    public async Task InstallUpdateAsync()
    {
        if (Status?.UpdatesAvailable != true || UpdateOffer == null || CheckingUpdate || UpdatePhase == UpdatePhase.Installing) return;
        Set(() => { UpdatePhase = UpdatePhase.Installing; InstallError = null; UpdateCheckMessage = null; });
        try
        {
            await backend.InstallUpdateAsync(); // request-exit follows a successful launch.
        }
        catch (Exception ex)
        {
            Set(() => { UpdatePhase = UpdatePhase.Failed; InstallError = "更新失败：" + ActionError(ex); });
        }
    }

    private static string ActionError(Exception ex) => ex is BackendException ? ex.Message : "出错了，请重试";

    public void DismissSettingsMessages()
    {
        if (!CheckingUpdate) UpdateCheckMessage = null;
        if (IsConfigured && !Linking) LinkError = null;
    }
}
