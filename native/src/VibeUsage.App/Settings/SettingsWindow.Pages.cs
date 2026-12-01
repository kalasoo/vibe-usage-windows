using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Panel;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;
using WinRT.Interop;

namespace VibeUsage.App.Settings;

/// <summary>
/// 通用, 数据同步, 数据目录 and 关于 (Mac <c>SettingsGeneralPage</c>,
/// <c>SettingsSyncPage</c>, <c>SettingsDirectoriesPage</c>,
/// <c>SettingsAboutPage</c>, modern). Windows has no menu bar text, Dock or
/// Dock preview. 通用 also selects the tray panel style. The
/// CLI has no 额外 Codex Home setting on Windows, so 数据目录 is the isolated
/// directories alone (docs/PARITY.md).
/// </summary>
internal sealed partial class SettingsWindow
{
    private static Grid Spaced(Grid card, double top)
    {
        card.Margin = new Thickness(0, top, 0, 0);
        return card;
    }

    // -- 通用 ---------------------------------------------------------------------------------------

    private void GeneralPage()
    {
        page.Children.Add(PageHeader("通用"));
        var s = model.Settings;
        var tray = Rows();
        tray.Children.Add(Row(true, Label("悬停托盘时显示费用"),
            [Switch(s?.ShowCostInTray ?? false, "悬停托盘时显示费用", "tray-cost", model.SetShowCostInTray, s != null)]));
        tray.Children.Add(Row(false, Label("悬停托盘时显示 Token"),
            [Switch(s?.ShowTokensInTray ?? false, "悬停托盘时显示 Token", "tray-tokens", model.SetShowTokensInTray, s != null)]));
        page.Children.Add(Card(tray));
        var start = Rows();
        start.Children.Add(Row(true, Label("开机自启动"),
            [Switch(model.LaunchAtLogin ?? false, "开机自启动", "autostart", model.SetLaunchAtLogin, model.LaunchAtLogin != null)]));
        page.Children.Add(Spaced(Card(start), 8));
        var appearance = Rows();
        var styles = new[] { (InterfaceStyle.Modern, "新版"), (InterfaceStyle.Classic, "经典") };
        appearance.Children.Add(Row(true, Label("界面样式"), new UIElement[] {
            Segmented("界面样式", styles, model.App.Style.Style, next => model.App.ChangeStyle(s => s.Select(next)))
        }));
        var modes = new[] { (QuotaDisplayMode.Used, "已用"), (QuotaDisplayMode.Remaining, "剩余") };
        appearance.Children.Add(Row(false, Label("订阅额度显示"), new UIElement[] {
            Segmented("订阅额度显示", modes, s?.QuotaDisplayMode ?? QuotaDisplayMode.Used, model.SetQuotaDisplayMode, s != null)
        }));
        page.Children.Add(Spaced(Card(appearance), 8));
    }

    // -- 数据同步 -----------------------------------------------------------------------------------

    private void SyncPage()
    {
        page.Children.Add(PageHeader("数据同步"));
        var rows = Rows();
        var key = model.Status?.ApiKeyDisplay;
        bool linked = model.IsConfigured && key != null;
        var value = linked
            ? TextLine(Theme.T(key!, 11, Face.Mono, Wt.Regular, Theme.Text), (11, Face.Mono))
            : TextLine(Theme.T("未配置", 13, Face.Text, Wt.Regular, Theme.Secondary), (13, Face.Text));
        Button action = model.Relinking
            ? Pill("取消", "relink-cancel", model.CancelRelink)
            : linked
                ? Pill("重新链接", "relink", model.StartRelink)
                : Pill("链接", "relink", model.StartRelink, kind: PillKind.Primary);
        rows.Children.Add(Row(true, RowLabel("API Key", model.RelinkError, Theme.RedBrush), [value, action], tall: model.RelinkError != null, spacing: 12));
        if (model.Relinking && model.RelinkCode is { } code) rows.Children.Add(CodeLine(code));
        rows.Children.Add(SyncRow());
        rows.Children.Add(Row(false, Label("重置配置"), [Pill("重置…", "reset", ConfirmReset)]));
        page.Children.Add(Card(rows));
    }

    /// <summary>The device-flow code to compare with the browser, while it waits: the key row's second line.</summary>
    private static FrameworkElement CodeLine(string code)
    {
        var g = new Grid { Height = 20, Margin = new Thickness(0, 0, 0, 10) };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Caption("验证码"));
        var value = Theme.T(code, 15, Face.Mono, Wt.Medium, Theme.Text, 0.9);
        value.IsTextSelectionEnabled = true;
        left.Children.Add(TextLine(value, (15, Face.Mono)));
        g.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(Icons.Spinner(12));
        right.Children.Add(Caption("等浏览器里确认…"));
        g.Children.Add(right);
        return g;
    }

    private FrameworkElement SyncRow()
    {
        var line = model.SyncLine;
        var bars = model.Bars;
        var right = new List<UIElement>();
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        if (bars.Length > 0)
        {
            var b = SyncBars(bars);
            b.Margin = new Thickness(0, 0, 4, 0);
            group.Children.Add(b);
        }
        if (line.Spinning) group.Children.Add(Icons.Spinner(12));
        if (line.Kind is { } kind) group.Children.Add(StatusDot(kind));
        var brush = line.Kind == StatusKind.Error ? Theme.RedBrush : !model.IsConfigured ? Theme.Tertiary : Theme.Secondary;
        bool small = model.IsConfigured;
        var tb = NumberText(line.Text, small ? 11 : 13, Wt.Regular, brush);
        tb.TextTrimming = TextTrimming.CharacterEllipsis;
        tb.MaxWidth = 300;
        ToolTipService.SetToolTip(tb, line.Text);
        AutomationProperties.SetLiveSetting(tb, AutomationLiveSetting.Polite);
        group.Children.Add(TextLine(tb, (small ? 11 : 13, Face.Text), (11, Face.Mono)));
        right.Add(group);
        return Row(false, Label("同步"), right.ToArray());
    }

    /// <summary>The last ten syncs as thin bars, oldest first: a success in the panel's warm white, a failure red; the newest stronger.</summary>
    private static FrameworkElement SyncBars(bool[] bars)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < bars.Length; i++)
        {
            bool newest = i == bars.Length - 1;
            row.Children.Add(new Rectangle
            {
                Width = 3,
                Height = 11,
                RadiusX = 1,
                RadiusY = 1,
                Fill = bars[i] ? Theme.Solid(Theme.InkC()) : Theme.RedBrush,
                Opacity = bars[i] ? (newest ? 0.9 : 0.42) : 1,
            });
        }
        // A panel has no Narrator node of its own: a non-focusable content control carries the name.
        var holder = new ContentControl { Content = row, IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(holder, $"最近 {bars.Length} 次同步");
        AutomationProperties.SetName(holder, $"最近 {bars.Length} 次同步，失败 {bars.Count(b => !b)} 次");
        return holder;
    }

    /// <summary>「重置…」 asks first, like the Mac system alert.</summary>
    private async void ConfirmReset()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = "确定要重置配置吗？",
            Content = "这将清除 API Key 并停止自动同步。",
            PrimaryButtonText = "重置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        ShellLog.Write("settings: reset asked");
        ContentDialogResult answer;
        try
        {
            answer = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            // Another dialog is already up (a double click).
            ShellLog.Write($"settings: reset dialog {ex.GetType().Name}");
            return;
        }
        ShellLog.Write($"settings: reset {(answer == ContentDialogResult.Primary ? "confirmed" : "cancelled")}");
        if (answer == ContentDialogResult.Primary) model.ResetConfig();
    }

    // -- 数据目录 -----------------------------------------------------------------------------------

    private void DirectoriesPage()
    {
        page.Children.Add(PageHeader("数据目录", advanced: true));
        page.Children.Add(SectionTitle("隔离运行时目录", top: 4));
        var rows = Rows();
        bool first = true;
        foreach (var (source, name, provider) in SettingsModel.RootSources)
        {
            rows.Children.Add(RootGroup(first, source, name, provider));
            first = false;
        }
        page.Children.Add(Card(rows));
        if (model.RootsError is { } error)
        {
            var tb = Wrapping(error, 11, Theme.RedBrush);
            tb.Margin = new Thickness(16, 8, 16, 0);
            page.Children.Add(tb);
        }
    }

    private FrameworkElement RootGroup(bool first, RootSource source, string name, Provider provider)
    {
        var group = new StackPanel();
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(Mark(provider, Theme.Strong));
        left.Children.Add(Label(name));
        var right = new List<UIElement>();
        if (model.RootsBusy)
        {
            var spin = Icons.Spinner(12);
            spin.Margin = new Thickness(0, 0, 8, 0);
            right.Add(spin);
        }
        right.Add(RoundButton(true, "root-add-" + source, $"给 {name} 添加目录…", () => AddRoot(source), !model.RootsBusy, "添加目录…"));
        group.Children.Add(Row(first, left, right.ToArray(), spacing: 0));
        var paths = model.RootsOf(source);
        if (paths.Length > 0)
        {
            var list = new StackPanel { Spacing = 6, Margin = new Thickness(22, 0, 0, 10) };
            foreach (var path in paths) list.Children.Add(PathLine(source, path));
            group.Children.Add(list);
        }
        return group;
    }

    /// <summary>The path in a field like the panel's, cut in the middle (the folders that tell two sandboxes apart are at the end), the round － beside it.</summary>
    private FrameworkElement PathLine(RootSource source, string path)
    {
        const double width = CardInner - 22 - 8 - 22 - 16;
        var (family, weight) = Theme.Font(Face.Mono, Wt.Regular);
        double Measure(string s)
        {
            var probe = new TextBlock { Text = s, FontFamily = family, FontWeight = weight, FontSize = 11, IsTextScaleFactorEnabled = false };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }
        var text = Theme.T(SettingsRules.MiddleTruncate(path, width, Measure), 11, Face.Mono, Wt.Regular, Theme.Text);
        var field = new Grid { Height = 24 };
        field.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = Inset });
        var line = TextLine(text, (11, Face.Mono));
        line.Margin = new Thickness(8, 0, 8, 0);
        field.Children.Add(line);
        ToolTipService.SetToolTip(field, path);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(field);
        var remove = RoundButton(false, "root-remove-" + source + "-" + path.GetHashCode(StringComparison.Ordinal), "移除此目录", () => model.EditRoot(source, path, add: false), !model.RootsBusy, "移除此目录");
        Grid.SetColumn(remove, 1);
        row.Children.Add(remove);
        return row;
    }

    /// <summary>The system folder picker, then the CLI's add-root.</summary>
    private async void AddRoot(RootSource source)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, Hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            model.EditRoot(source, folder.Path, add: true);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"settings folder picker: {ex.GetType().Name}");
        }
    }

    // -- 关于 ---------------------------------------------------------------------------------------

    private void AboutPage()
    {
        page.Children.Add(PageHeader("关于"));
        var version = SettingsRules.Version(model.Status);

        var identity = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 10) };
        var icon = AppIcon(68, small: false);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        identity.Children.Add(icon);
        var name = TextLine(Theme.T("Vibe Usage", 13, Face.Text, Wt.SemiBold, Theme.Text, -0.13), (13, Face.Text));
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.Margin = new Thickness(0, 8, 0, 0);
        identity.Children.Add(name);
        var ver = NumberLine("版本 " + version, 11, Wt.Regular, Theme.Secondary);
        ver.HorizontalAlignment = HorizontalAlignment.Center;
        ver.Margin = new Thickness(0, 2, 0, 0);
        identity.Children.Add(ver);
        page.Children.Add(Card(identity));

        page.Children.Add(SectionTitle("更新"));
        page.Children.Add(Card(UpdateRows(version)));

        page.Children.Add(SectionTitle("诊断"));
        page.Children.Add(Card(DiagnosticRows()));

        page.Children.Add(SectionTitle("链接"));
        var links = Rows();
        links.Children.Add(LinkRow(true, "vibe-usage", SettingsRules.CliRepository, GitHubMark()));
        links.Children.Add(LinkRow(false, "vibe-usage-windows", SettingsRules.AppRepository, GitHubMark()));
        links.Children.Add(LinkRow(false, "VibeCafé", SettingsRules.SiteUrl(model.Status?.ApiUrl), Icons.Globe(Theme.Strong)));
        page.Children.Add(Card(links));

        var copyright = NumberLine("© 2026 VibeCafé · MIT 许可证", 11, Wt.Regular, Theme.Secondary);
        copyright.HorizontalAlignment = HorizontalAlignment.Center;
        copyright.Margin = new Thickness(0, 14, 0, 0);
        page.Children.Add(copyright);
    }

    /// <summary>
    /// 更新: the version and 「检查更新…」 (only when clicked). A found version
    /// adds 「安装更新」, which downloads, checks and installs without asking
    /// again (docs/PARITY.md 平台差异 5); the result of a check stays under
    /// the version. External-test builds do not update themselves: no button.
    /// </summary>
    private StackPanel UpdateRows(string version)
    {
        var rows = Rows();
        var offer = model.UpdateOffer;
        string? message = model.UpdatePreferenceError ?? model.UpdateMessage ?? (offer != null ? "发现新版本 " + offer.Version : null);
        var captionBrush = model.UpdatePhase == UpdatePhase.Failed || message?.StartsWith("检查失败", StringComparison.Ordinal) == true
            ? Theme.RedBrush : Theme.Secondary;
        var right = new List<UIElement>();
        if (model.Status?.UpdatesAvailable == true)
        {
            right.Add(Pill("检查更新…", "update-check", model.CheckUpdate, enabled: !model.CheckingUpdate && model.UpdatePhase != UpdatePhase.Installing));
            if (offer != null)
            {
                bool installing = model.UpdatePhase == UpdatePhase.Installing;
                right.Add(Pill(installing ? "正在下载更新…" : model.UpdatePhase == UpdatePhase.Failed ? "重试" : "安装更新", "update-install",
                    model.InstallUpdate, enabled: !installing && !model.CheckingUpdate, name: installing ? "正在下载更新…" : "安装更新 " + offer.Version));
            }
        }
        rows.Children.Add(Row(true, RowLabel("版本 " + version, message, captionBrush), right.ToArray(), tall: message != null));
        if (model.Status?.UpdatesAvailable == true && model.Settings is { } settings)
        {
            var caption = model.App.UpdateChannelCaption;
            var channel = Segmented<UpdateChannel>("update-channel",
                new (UpdateChannel, string)[] { (UpdateChannel.Stable, "稳定版"), (UpdateChannel.Preview, "预览版") },
                settings.UpdateChannel, model.SetUpdateChannel,
                enabled: model.UpdatePhase != UpdatePhase.Installing && !model.SavingUpdatePreference);
            rows.Children.Add(Row(false, RowLabel("更新通道", caption), [channel], tall: caption != null));
            rows.Children.Add(Row(false, Label("自动检查更新"),
                [Switch(settings.AutoCheckUpdates, "自动检查更新", "auto-check-updates", model.SetAutoCheckUpdates, !model.SavingUpdatePreference)]));
        }
        return rows;
    }

    /// <summary>
    /// 诊断: 「复制诊断信息」 collects once per click (only then), copies it and
    /// shows the same text underneath — the native app's report (「Vibe Usage
    /// 原生版诊断报告」), whitelisted fields only. 「导出诊断日志」 in test builds.
    /// </summary>
    private StackPanel DiagnosticRows()
    {
        var rows = Rows();
        UIElement icon;
        string title;
        if (model.DiagnosticsBusy)
        {
            icon = Icons.Spinner(12);
            title = "复制";
        }
        else if (model.DiagnosticsCopied)
        {
            icon = CheckMark();
            title = "已复制";
        }
        else
        {
            icon = Icons.Copy(Theme.Text);
            title = "复制";
        }
        var copy = Pill(title, "diagnostics-copy", () => model.CollectDiagnostics(CopyToClipboard), enabled: !model.DiagnosticsBusy, icon: icon,
            name: model.DiagnosticsCopied ? "已复制诊断信息" : "复制诊断信息");
        var message = model.DiagnosticsMessage;
        rows.Children.Add(Row(true, RowLabel("复制诊断信息", message, message?.StartsWith("收集失败", StringComparison.Ordinal) == true ? Theme.RedBrush : Theme.Secondary),
            [copy], tall: message != null));
        if (model.DiagnosticsText is { } text) rows.Children.Add(DiagnosticPreview(text));
        if (model.Status?.TestDiagnosticsAvailable == true)
        {
            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleLine.Children.Add(Label("导出诊断日志"));
            titleLine.Children.Add(Tag("测试版"));
            left.Children.Add(titleLine);
            if (model.ExportMessage is { } m) left.Children.Add(Wrapping(m, 11, Theme.Secondary));
            rows.Children.Add(Row(false, left, [Pill("导出…", "diagnostics-export", ExportDiagnostics)], tall: model.ExportMessage != null));
        }
        return rows;
    }

    private static FrameworkElement DiagnosticPreview(string text)
    {
        var tb = Theme.T(text, 11, Face.Mono, Wt.Regular, Theme.Secondary);
        tb.TextWrapping = TextWrapping.Wrap;
        tb.IsTextSelectionEnabled = true;
        tb.LineHeight = Theme.LineHeight(11, Face.Mono) + 4;
        tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        tb.Margin = new Thickness(10, 8, 10, 8);
        var scroll = new ScrollViewer
        {
            Content = tb,
            MaxHeight = 118,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        return new Border { CornerRadius = new CornerRadius(6), Background = Inset, Child = scroll, Margin = new Thickness(0, 0, 0, 10) };
    }

    /// <summary>CI: 「复制诊断信息」 as if clicked (the about-copied scene).</summary>
    public void CollectDiagnosticsForScene() => model.CollectDiagnostics(CopyToClipboard);

    /// <summary>The text collected for this click, as plain text on the clipboard.</summary>
    private static bool CopyToClipboard(string text)
    {
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return true;
        }
        catch (Exception ex)
        {
            ShellLog.Write($"settings clipboard: {ex.GetType().Name}");
            return false;
        }
    }

    private async void ExportDiagnostics()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"vibe-usage-diagnostics-{DateTimeOffset.Now.ToUnixTimeSeconds()}" };
            picker.FileTypeChoices.Add("JSON Lines", [".jsonl"]);
            InitializeWithWindow.Initialize(picker, Hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            model.ExportTestDiagnostics(file.Path);
        }
        catch (Exception ex)
        {
            ShellLog.Write($"settings save picker: {ex.GetType().Name}");
        }
    }

    /// <summary>One row of 链接: a mark, the name, a grey ↗; the whole row opens the link, a soft wash under the pointer (Mac <c>SettingsLinkRow</c>).</summary>
    private FrameworkElement LinkRow(bool first, string title, string? url, FrameworkElement mark)
    {
        var slot = new Grid { MinHeight = 37 };
        if (!first) slot.Children.Add(Theme.RuleLine());
        var wash = new Border { CornerRadius = new CornerRadius(6), Background = Theme.Transparent, Margin = new Thickness(-8, 1, -8, 0) };
        var line = new Grid { Margin = new Thickness(0, 1, 0, 0), Background = Theme.Transparent };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var markSlot = new Grid { Width = 22, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        mark.VerticalAlignment = VerticalAlignment.Center;
        markSlot.Children.Add(mark);
        left.Children.Add(markSlot);
        left.Children.Add(Label(title));
        line.Children.Add(left);
        var arrow = new Canvas { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        arrow.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, 1, 8, 8, 1), Geo.Poly(false, 2.6, 1, 8, 1, 8, 6.4)), Theme.Tertiary, 1.2));
        line.Children.Add(arrow);
        var inside = new Grid();
        inside.Children.Add(wash);
        inside.Children.Add(line);
        var b = Bare(inside, "link-" + title, title, () => { if (url != null) model.OpenLink(url, title); },
            on => wash.Background = on && url != null ? Theme.Solid(Theme.Hex(0xFFFFFF, 0.05)) : Theme.Transparent, url);
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.IsEnabled = url != null;
        AutomationProperties.SetHelpText(b, "在浏览器中打开");
        b.Margin = new Thickness(0, 0, 0, 0);
        slot.Children.Add(b);
        return slot;
    }

    /// <summary>The GitHub mark (Simple Icons, CC0 1.0), the same path the Mac draws; a GitHub trademark, used only to label links to GitHub.</summary>
    private static FrameworkElement GitHubMark()
    {
        const string markup = "F0 M12 .297c-6.63 0-12 5.373-12 12 0 5.303 3.438 9.8 8.205 11.385.6.113.82-.258.82-.577 0-.285-.01-1.04-.015-2.04-3.338.724-4.042-1.61-4.042-1.61C4.422 18.07 3.633 17.7 3.633 17.7c-1.087-.744.084-.729.084-.729 1.205.084 1.838 1.236 1.838 1.236 1.07 1.835 2.809 1.305 3.495.998.108-.776.417-1.305.76-1.605-2.665-.3-5.466-1.332-5.466-5.93 0-1.31.465-2.38 1.235-3.22-.135-.303-.54-1.523.105-3.176 0 0 1.005-.322 3.3 1.23.96-.267 1.98-.399 3-.405 1.02.006 2.04.138 3 .405 2.28-1.552 3.285-1.23 3.285-1.23.645 1.653.24 2.873.12 3.176.765.84 1.23 1.91 1.23 3.22 0 4.61-2.805 5.625-5.475 5.92.42.36.81 1.096.81 2.22 0 1.606-.015 2.896-.015 3.286 0 .315.21.69.825.57C20.565 22.092 24 17.592 24 12.297c0-6.627-5.373-12-12-12";
        var inner = new Canvas { Width = 24, Height = 24 };
        inner.Children.Add(new Path { Data = Geo.FromMarkup(markup), Fill = Theme.Strong });
        return new Viewbox { Width = 14, Height = 14, Child = inner, IsHitTestVisible = false };
    }
}
