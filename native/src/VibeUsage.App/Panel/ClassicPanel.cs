using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VibeUsage.App.Settings;
using VibeUsage.App.State;
using VibeUsage.Display;
using Windows.UI.Text;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private bool drawingClassic;
    private bool classicInstallerStarted;
    private static SolidColorBrush ClassicBrush(uint rgb) => Theme.Solid(Theme.Hex(rgb));
    private static TextBlock ClassicText(string value, double size = 12, uint color = 0xA1A1A1, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = ClassicBrush(color),
        FontWeight = new FontWeight { Weight = (ushort)(bold ? 600 : 400) },
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    // The frozen panel's font-mono uses JetBrains Mono; WinUI can synthesize the heavier weights.
    private static TextBlock ClassicMono(string value, double size, uint color, ushort weight = 400)
    {
        var text = ClassicText(value, size, color);
        text.FontFamily = Theme.Font(Face.Mono, weight == 400 ? Wt.Regular : Wt.Medium).Family;
        text.FontWeight = new FontWeight { Weight = weight };
        return text;
    }

    private static StackPanel Vertical(double gap, params UIElement[] items)
    {
        var stack = new StackPanel { Spacing = gap };
        foreach (var item in items) stack.Children.Add(item);
        return stack;
    }

    private static StackPanel Across(double gap, params UIElement[] items)
    {
        var stack = Vertical(gap, items);
        stack.Orientation = Orientation.Horizontal;
        stack.VerticalAlignment = VerticalAlignment.Center;
        return stack;
    }

    private static Grid Split(FrameworkElement leading, FrameworkElement trailing)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(trailing, 1);
        grid.Children.Add(leading);
        grid.Children.Add(trailing);
        return grid;
    }

    private static Grid EqualColumns(double gap, params FrameworkElement[] items)
    {
        var grid = new Grid { ColumnSpacing = gap };
        foreach (var item in items)
        {
            Grid.SetColumn(item, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(item);
        }
        return grid;
    }

    private static Border ClassicBox(UIElement child, Thickness pad, uint fill = 0x171717, double radius = 4,
        uint line = 0x292929, double stroke = 1) => new()
    {
        Child = child, Padding = pad, Background = ClassicBrush(fill), BorderBrush = ClassicBrush(line),
        BorderThickness = new Thickness(stroke), CornerRadius = new CornerRadius(radius),
    };

    private Button ClassicButton(string label, string key, Action action, uint color = 0x808080, uint? fill = null,
        double size = 11, double radius = 4, string? tip = null)
    {
        var text = ClassicText(label, size, color);
        UIElement face = fill is uint bg ? ClassicBox(text, new Thickness(8, 3, 8, 3), bg, radius, stroke: 0) : text;
        return Bare(face, key, label, action, on => text.Opacity = on ? .8 : 1, tip);
    }

    private static Border ClassicDivider() => new() { Background = ClassicBrush(0x292929), Height = 1 };

    // The frozen panel keeps the last six characters visible in narrow columns.
    private static FrameworkElement ClassicName(string value, double size, uint color)
    {
        if (value.Length <= 6) return ClassicText(value, size, color);
        var label = NameWithTail(value, part => ClassicText(part, size, color));
        ToolTipService.SetToolTip(label, value);
        return label;
    }

    private static FrameworkElement NameWithTail(string value, Func<string, FrameworkElement> part)
    {
        const int tailLength = 6;
        if (value.Length <= tailLength) return part(value);
        var elements = StringInfo.ParseCombiningCharacters(value);
        if (elements.Length <= tailLength) return part(value);
        int tailStart = elements[^tailLength];
        var label = Split(part(value[..tailStart]), part(value[tailStart..]));
        label.ColumnSpacing = 0;
        label.HorizontalAlignment = HorizontalAlignment.Left;
        return label;
    }

    private void RenderClassic()
    {
        classicAnchor = null;
        menuLayer.Children.Clear();
        if (!drawingClassic)
        {
            drawingClassic = true;
            HideTooltip();
            HideUsageFloat();
            remainderLayer.Children.Clear();
            scroller.ChangeView(null, 0, null, true);
        }
        focusables.Clear();
        usageFocusKeys.Clear();
        cards.Children.Clear();
        headerHost.Children.Clear();
        rowHost.Children.Clear();
        footerHost.Children.Clear();
        root.Background = ClassicBrush(0x0A0A0A);
        scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        cards.Padding = new Thickness(16);
        cards.Spacing = model.IsConfigured ? 14 : 16;
        headerHost.Children.Add(Vertical(0, ClassicHeader(), ClassicDivider()));
        footerHost.Children.Add(Vertical(0, ClassicDivider(), ClassicFooter()));
        if (StylePreference.InviteBannerEnabled && model.Style.Invite) cards.Children.Add(StyleBanner(true));
        if (model.IsConfigured && model.ClassicError is { } error)
        {
            var alert = ClassicText("用量刷新失败，当前显示可能是旧数据：" + error, 11, 0xFF6B6B);
            alert.TextWrapping = TextWrapping.Wrap;
            alert.MaxLines = 2;
            ToolTipService.SetToolTip(alert, error);
            cards.Children.Add(alert);
        }
        cards.Children.Add(ClassicQuotas());
        if (!model.IsConfigured)
        {
            cards.Children.Add(ClassicDivider());
            cards.Children.Add(ClassicLogin());
        }
        else if (model.ClassicHasData == true)
        {
            cards.Children.Add(ClassicDivider());
            cards.Children.Add(ClassicControls());
            var data = model.ClassicFigures(editingClassicDates && classicFrom is { } from && classicTo is { } to ? new UsageRange(from, to) : null);
            cards.Children.Add(ClassicSummary(data));
            cards.Children.Add(ClassicTrend(data));
            cards.Children.Add(ClassicDistributions(data));
            if (model.ClassicLoading)
                foreach (UIElement child in cards.Children) child.Opacity = .72;
        }
        else if (model.ClassicHasData == false || model.ClassicError != null)
        {
            var empty = Vertical(10, Icons.Fluent("\uE715", 32, ClassicBrush(0x4D4D4D)),
                ClassicText("暂无数据", 15), ClassicText("使用 AI 编程工具后数据将自动同步", 13, 0x616161));
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            foreach (FrameworkElement child in empty.Children) child.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            cards.Children.Add(Body(200, empty));
        }
        else
        {
            cards.Children.Add(ClassicDivider());
            Border Block(double h) => ClassicBox(new Grid { Height = h - 2 }, new Thickness(0));
            cards.Children.Add(EqualColumns(8, Block(70), Block(70), Block(70), Block(70)));
            cards.Children.Add(Block(238));
            cards.Children.Add(Vertical(10, EqualColumns(10, Block(190), Block(190)), EqualColumns(10, Block(190), Block(190))));
        }
        if (model.IsConfigured && (model.ClassicLoading || model.ClassicHasData == null && model.ClassicError == null))
        {
            var pill = ClassicBox(Across(8, Icons.Spinner(14), ClassicText("加载中")), new Thickness(12, 8, 12, 8), 0x282828, 16);
            pill.HorizontalAlignment = HorizontalAlignment.Center;
            pill.VerticalAlignment = VerticalAlignment.Top;
            pill.Margin = new Thickness(0, 90, 0, 0);
            rowHost.Children.Add(pill);
            // Overlay the scrolling middle without changing the header's height.
            Grid.SetRow(rowHost, 2);
            Canvas.SetZIndex(rowHost, 1);
            rowHost.IsHitTestVisible = false;
        }
        else ResetClassicOverlay();
        if (classicDropdown != null && classicAnchor == null) CloseMenu(redraw: false);
    }

    private void ResetClassicOverlay()
    {
        Grid.SetRow(rowHost, 1);
        Canvas.SetZIndex(rowHost, 0);
        rowHost.IsHitTestVisible = true;
    }

    private Grid ClassicHeader()
    {
        var title = Across(6, ClassicText("Vibe Usage", 15, 0xFFFFFF, true));
        if (model.Status?.IsDev == true) title.Children.Add(ClassicMono("DEBUG", 10, 0xFB923C, 700));
        if (model.UpdateOffer != null)
        {
            var label = classicInstallerStarted ? "正在启动安装…" :
                model.UpdatePhase == UpdatePhase.Failed ? model.InstallError + "，点此重试" : model.PanelUpdateButton.Label;
            var update = ClassicButton(label, "update", async () => {
                await model.InstallUpdateAsync();
                classicInstallerStarted = model.UpdatePhase == UpdatePhase.Installing;
                Render();
            }, 0x66B3FF, 0x1D2934, 10, tip: model.UpdatePhase == UpdatePhase.Idle ? $"发现新版本 {model.UpdateOffer.Version}，点击更新" : label);
            update.IsEnabled = model.UpdatePhase != UpdatePhase.Installing;
            update.MaxWidth = 180;
            title.Children.Add(update);
        }
        Button Link(string label, string key, string page) => Bare(ClassicBox(Across(3,
            ClassicText(label, 11, 0x808080), Icons.ArrowUpRight(ClassicBrush(0x808080))),
            new Thickness(8, 3, 8, 3), 0x272727, 4, 0x454545, .5), key, label, () => model.OpenWeb(page));
        var web = Link("详情", "web", "usage");
        var rank = Link("排行榜", "rank", "rank");
        web.IsEnabled = rank.IsEnabled = !string.IsNullOrEmpty(model.Status?.ApiUrl);
        var row = Split(title, Across(6, web, rank, ClassicButton("设置", "settings",
            () => SettingsRequested?.Invoke(SettingsDestination.Default), fill: 0x292929)));
        row.Padding = new Thickness(16, 12, 16, 8);
        return row;
    }

    private Grid ClassicFooter()
    {
        bool busy = model.IsConfigured && model.Sync.Status == "syncing";
        bool failed = model.IsConfigured && model.Sync.Status == "error";
        string sync = !model.IsConfigured ? "本地配额可直接使用" : busy ? "同步中..." : failed ? model.Sync.Message ?? "同步失败" :
            model.LastSuccessfulSync is { } last ? "上次同步: " + SyncLabel.Relative(last, model.Now) : "就绪";
        Button ActionButton(string label, string glyph, string key, Action action) => Bare(Across(4,
            Icons.Fluent(glyph, 12, ClassicBrush(0x808080)), ClassicText(label, 11, 0x808080)), key, label, action);
        var refresh = ActionButton("更新数据", "\uE72C", "sync", () => {
            if (model.IsConfigured) model.TriggerSync();
            model.RefreshQuotas(null);
        });
        refresh.IsEnabled = !busy;
        var row = Split(Across(6, Icons.ClassicSyncMark(busy, failed), ClassicText(sync, 11, 0x616161)),
            Across(12, refresh, ActionButton("关闭", Icons.Power, "quit", QuitFromFooter)));
        row.Padding = new Thickness(16, 8, 16, 8);
        return row;
    }

    private FrameworkElement StyleBanner(bool invite)
    {
        var body = invite ? Split(ClassicText("Vibe Usage 有新版皮肤了，要不要试试看？", 12, 0xD1D1D1),
            Across(4, ClassicButton("先不用", "style-dismiss", () => model.ChangeStyle(s => s.Dismiss())),
                ClassicButton("切换新版", "style-try", () => model.ChangeStyle(s => s.TryModern()), 0, 0xFFFFFF, 12, 12)))
            : Split(ClassicButton("想换回经典，可以在 设置 → 通用 → 界面样式 里切换", "style-settings", () => {
                model.ChangeStyle(s => s.Dismiss());
                SettingsRequested?.Invoke(new SettingsDestination.OnPage(SettingsPage.General));
            }, 0xCFD1D3, size: 13), ClassicButton("×", "style-dismiss", () => model.ChangeStyle(s => s.Dismiss()), tip: "关闭"));
        return ClassicBox(body, new Thickness(10, 6, 7, 6), invite ? 0x141414u : 0x22262Au, invite ? 4 : 10);
    }

    private FrameworkElement ClassicLogin()
    {
        var stack = Vertical(8, ClassicText("用量统计（可选）", 13, 0xFFFFFF, true),
            ClassicText("登录 Vibe Usage 后可同步 Token 与查看统计；不影响上方订阅配额。", 11, 0x808080));
        if (model.LinkCode != null)
        {
            stack.Children.Add(ClassicText("请确认浏览器中显示的验证码与下方一致"));
            stack.Children.Add(ClassicText("验证码", 10));
            stack.Children.Add(ClassicMono(model.LinkCode, 22, 0xFFFFFF, 600));
        }
        if (model.LinkError != null) stack.Children.Add(ClassicText(model.LinkError, 12, 0xEF4444));
        var label = model.Linking ? "等待浏览器确认…" : "登录并链接数据";
        var face = ClassicText(label, 13, 0, true);
        face.HorizontalAlignment = HorizontalAlignment.Center;
        var login = Bare(ClassicBox(face, new Thickness(8), 0xFFFFFF, 6), "link", label, () => _ = model.StartLinkAsync());
        login.HorizontalAlignment = HorizontalAlignment.Stretch;
        login.IsEnabled = !model.Linking;
        stack.Children.Add(login);
        if (model.Linking) stack.Children.Add(ClassicButton("取消，重新开始", "cancel-link", () => _ = model.CancelLinkAsync()));
        return ClassicBox(stack, new Thickness(12));
    }
}
