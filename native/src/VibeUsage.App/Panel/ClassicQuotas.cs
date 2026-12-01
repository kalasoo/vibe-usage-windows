using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VibeUsage.App.Settings;
using VibeUsage.App.State;
using VibeUsage.Display;
using Windows.ApplicationModel.DataTransfer;
using B = VibeUsage.Backend;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private const double QuotaStep = 248;
    private readonly HashSet<B.Provider> classicExpanded = [];
    private B.Provider? draggingClassicTab;
    private ScrollViewer? quotaStrip;

    private FrameworkElement ClassicQuotas()
    {
        var catalog = model.Products;
        var enabled = model.Settings?.SelectedQuotaProductIds ?? Array.Empty<B.Provider>();
        var reading = QuotaRefresh.Reading(model.Quotas, enabled);
        var order = (model.Settings?.QuotaProductOrder ?? Array.Empty<B.Provider>()).Concat(catalog.Select(p => p.Provider))
            .Distinct().Where(p => catalog.Any(product => product.Provider == p)).OrderByDescending(enabled.Contains).ToArray();
        var active = model.Settings?.QuotaSelectedTabId;
        var visible = order.Where(enabled.Contains).ToArray();
        if (active == null || !visible.Contains(active.Value)) active = visible.Length > 0 ? visible[0] : null;
        var tabs = Across(6);
        void DropOn(UIElement target, B.Provider? before)
        {
            target.AllowDrop = true;
            target.DragOver += (_, e) => { if (draggingClassicTab != null) e.AcceptedOperation = DataPackageOperation.Move; };
            target.Drop += (_, e) => {
                if (draggingClassicTab is not { } p || before == p) return;
                var group = order.Where(id => enabled.Contains(id) == enabled.Contains(p)).ToArray();
                if (SubscriptionOrder.Move(order, group, p, before) is { } moved)
                    model.SaveClassicQuotaView(B.SettingChange.QuotaProductOrder(moved.OrderByDescending(enabled.Contains).ToArray()));
                e.Handled = true;
            };
        }
        foreach (var p in order)
        {
            var product = catalog.First(item => item.Provider == p);
            var q = model.Quotas?.Snapshots.FirstOrDefault(s => s.Provider == p);
            var on = enabled.Contains(p);
            bool paused = q?.LiveFailure?.Code is "proxyNotDetected" or "proxyUnsupported" or "egressRegionUnsupported" or "egressUnconfirmed";
            bool warning = on && reading?.Contains(p) != true && q != null && (q.Status.Kind != "ok" || paused);
            var tip = product.DisplayName + (!on ? " · 未启用" : warning ? (paused ? " · 读取已暂停" : " · 数据异常") : "");
            var mark = new Grid { Width = 30, Height = 30, Opacity = on ? 1 : .45 };
            mark.Children.Add(Icons.Mark(DisplayMapping.Provider(p), 20, ClassicBrush(0xFFFFFF)));
            if (warning) mark.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                Background = ClassicBrush(0xF2B840), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top });
            var tab = Bare(ClassicBox(mark, new Thickness(0), p == active ? 0x1C1C1Cu : 0x0A0A0Au, 7,
                p == active ? 0x444444u : 0x0A0A0Au), "classic-tab-" + p, tip, () => {
                if (!on) { SettingsRequested?.Invoke(new SettingsDestination.Quotas(p)); return; }
                quotaStrip?.ChangeView(Array.IndexOf(visible, p) * QuotaStep, null, null, true);
                PersistLeadingTab(p);
            }, tooltip: tip);
            tab.CanDrag = true;
            tab.DragStarting += (_, e) => { draggingClassicTab = p; e.AllowedOperations = DataPackageOperation.Move; };
            tab.DropCompleted += (_, _) => draggingClassicTab = null;
            DropOn(tab, p);
            tabs.Children.Add(tab);
        }
        var space = new Grid { Background = Theme.Transparent };
        DropOn(space, null);
        var gear = Bare(Icons.Fluent(Icons.Gear, 13, ClassicBrush(0xA1A1A1)), "gear", "打开订阅配额设置",
            () => SettingsRequested?.Invoke(new SettingsDestination.Quotas()), tooltip: "打开订阅配额设置");
        gear.Width = gear.Height = 30;
        var top = Split(space, gear);
        top.Children.Add(tabs);
        tabs.HorizontalAlignment = HorizontalAlignment.Left;
        var section = Vertical(8, top);
        quotaStrip = null;
        if (visible.Length == 0) return section;
        var row = Across(8);
        foreach (var p in visible)
        {
            var q = model.Quotas?.Snapshots.FirstOrDefault(s => s.Provider == p) ?? new B.Quota(p, new("noData"));
            var card = ClassicProvider(q, catalog.First(item => item.Provider == p).DisplayName, reading?.Contains(p) == true);
            card.Width = QuotaStep - 8;
            row.Children.Add(card);
        }
        var scroll = new ScrollViewer { Content = row, HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        quotaStrip = scroll;
        var initial = Array.IndexOf(visible, active!.Value);
        scroll.Loaded += (_, _) => scroll.ChangeView(initial * QuotaStep, null, null, true);
        scroll.ViewChanged += (_, e) => {
            if (quotaStrip != scroll || e.IsIntermediate || scroll.ScrollableWidth == 0 || classicPan != null) return;
            var index = Math.Clamp((int)Math.Round(scroll.HorizontalOffset / QuotaStep), 0, visible.Length - 1);
            PersistLeadingTab(visible[index]);
        };
        scroll.PointerWheelChanged += (_, e) => {
            var delta = e.GetCurrentPoint(scroll).Properties.MouseWheelDelta;
            double next = Math.Clamp(scroll.HorizontalOffset - Math.Sign(delta) * QuotaStep, 0, scroll.ScrollableWidth);
            if (next == scroll.HorizontalOffset) return;
            scroll.ChangeView(next, null, null, true);
            e.Handled = true;
        };
        scroll.PointerPressed += (_, e) => {
            if (scroll.ScrollableWidth <= 0 || !e.GetCurrentPoint(scroll).Properties.IsLeftButtonPressed) return;
            classicPan = (e.GetCurrentPoint(scroll).Position.X, scroll.HorizontalOffset);
        };
        scroll.PointerMoved += (_, e) => {
            if (classicPan is not { } pan) return;
            var point = e.GetCurrentPoint(scroll);
            if (!point.Properties.IsLeftButtonPressed) { classicPan = null; return; }
            if (Math.Abs(point.Position.X - pan.X) < 4) return;
            scroll.CapturePointer(e.Pointer);
            scroll.ChangeView(pan.Offset + pan.X - point.Position.X, null, null, true);
        };
        scroll.PointerReleased += (_, e) => {
            if (classicPan == null) return;
            classicPan = null;
            scroll.ReleasePointerCapture(e.Pointer);
            var index = Math.Clamp((int)Math.Round(scroll.HorizontalOffset / QuotaStep), 0, visible.Length - 1);
            scroll.ChangeView(index * QuotaStep, null, null, true);
            PersistLeadingTab(visible[index]);
        };
        scroll.PointerCaptureLost += (_, _) => classicPan = null;
        section.Children.Add(scroll);
        if (model.ClassicQuotaError is { } error) section.Children.Add(ClassicText(error, 11, 0xF87171));
        return section;
    }

    private (double X, double Offset)? classicPan;
    private void PersistLeadingTab(B.Provider p)
    {
        if (model.Settings?.QuotaSelectedTabId != p)
            model.SaveClassicQuotaView(B.SettingChange.QuotaSelectedTabId(p));
    }

    private FrameworkElement ClassicProvider(B.Quota raw, string name, bool reading)
    {
        var q = DisplayMapping.Quota(raw);
        var title = Across(6, Icons.Mark(q.Provider, 18, ClassicBrush(0xFFFFFF)), ClassicText(name, 13, 0xFFFFFF, true));
        if (q.ResetCreditsCount > 0) title.Children.Add(ClassicText($"重置券 ×{q.ResetCreditsCount}", 9, 0xF2B840));
        var badges = Across(3);
        if (reading) badges.Children.Add(Icons.Spinner(12));
        if (q.PlanLabel is { } plan)
        {
            var pill = ClassicBox(ClassicName(plan, 10, 0x8C8C8C), new Thickness(7, 2, 7, 2), 0x373737, 10, stroke: 0);
            pill.MaxWidth = 120;
            ToolTipService.SetToolTip(pill, plan);
            badges.Children.Add(pill);
        }
        var stack = Vertical(10, Split(title, badges));
        bool signIn = q.Status == QuotaStatus.NoData && q.SignIn != null && !reading;
        if (q.Status == QuotaStatus.Ok)
        {
            var meters = ClassicQuota.Meters(q).ToArray();
            var rows = Vertical(6);
            if (ClassicQuota.FiveHourPlaceholder(q, raw.FiveHourNotEnforced) is string info)
                rows.Children.Add(Across(6, ClassicMono("5h", 11, 0x666666), ClassicText(info, 11)));
            bool expanded = classicExpanded.Contains(raw.Provider);
            foreach (var m in meters.Take(expanded ? meters.Length : 3)) rows.Children.Add(ClassicMeter(m));
            if (rows.Children.Count == 0) rows.Children.Add(ClassicText("暂无订阅配额数据", 11, 0x737373));
            stack.Children.Add(rows);
            if (meters.Length > 3) stack.Children.Add(ClassicButton(expanded ? "收起" : $"另有 {meters.Length - 3} 项",
                "quota-fold-" + raw.Provider, () => { if (!classicExpanded.Remove(raw.Provider)) classicExpanded.Add(raw.Provider); Render(); }));
        }
        else
        {
            string message = ClassicQuota.Status(q, name, reading, model.Detected?.Contains(q.Provider) == true,
                DisplayMapping.Region(model.Settings?.ZCodeQuotaRegion ?? B.ZCodeRegion.BigModel), raw.Status.Message);
            var text = ClassicText(message, 11, 0x808080);
            text.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(q.Status is QuotaStatus.NoData ? text : Split(text, ClassicButton("重试", "retry-" + raw.Provider,
                () => model.RefreshQuotas(q.Provider == Provider.Codex ? q.Provider : null), 0xC7C7C7, 0x363636, radius: 12)));
        }
        if (ClassicQuota.Source(q) is string note)
        {
            var text = ClassicText(note, 10, 0xA3A3A3);
            text.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(text);
        }
        if (q.Status == QuotaStatus.Ok && q.SourceLabel != null && q.DataAsOf is { } at)
            stack.Children.Add(ClassicText("记录时间 " + at.LocalDateTime.ToString("G"), 10));
        var face = ClassicBox(stack, new Thickness(12, 11, 12, 11));
        return signIn ? Bare(face, "cursor-signin", q.SignIn == CursorSignIn.Required ? "需要登录 Cursor" : "Cursor 登录已失效",
            () => SettingsRequested?.Invoke(new SettingsDestination.Quotas(B.Provider.Cursor, SignIn: true))) : face;
    }

    private static string ElapsedPercent(double n) => n < .05 ? "0%" : (n < 1 ? n.ToString("F1") : Math.Round(n, MidpointRounding.AwayFromZero).ToString("0")) + "%";

    private Grid ClassicMeter(QuotaMeter meter)
    {
        var w = meter.Window;
        var mode = model.QuotaMode;
        var quotaText = ClassicQuota.PercentText(w.Utilization, mode);
        uint color = w.Utilization < 70 ? 0xD9D9D9u : w.Utilization < 90 ? 0xF59E0Bu : 0xF04545u;
        Border Bar(double pct, double height, uint fill)
        {
            var inner = new Border { Background = ClassicBrush(fill), Height = height, CornerRadius = new CornerRadius(height),
                HorizontalAlignment = HorizontalAlignment.Left };
            var track = ClassicBox(inner, new Thickness(0), 0x373737, height, stroke: 0);
            track.SizeChanged += (_, _) => inner.Width = track.ActualWidth * Math.Clamp(pct, 0, 100) / 100;
            return track;
        }
        var bars = Vertical(2, Bar(mode.Percent(w.Utilization), 6, color));
        bars.VerticalAlignment = VerticalAlignment.Center;
        var left = (w.ResetsAt - model.Now)?.TotalSeconds;
        var remaining = left > 0 ? ClassicUsage.Duration(left.Value) : "已重置";
        var time = left != null ? "重置  剩余 " + remaining : "时间  未知";
        if (left.HasValue && w.WindowSeconds is > 0 and double seconds)
        {
            double elapsed = Math.Clamp(100 * (1 - Math.Max(0, left.Value) / seconds), 0, 100);
            bars.Children.Add(Bar(mode.Percent(elapsed), 3, 0x7A7A7A));
            time = $"时间  已过去 {ElapsedPercent(elapsed)} · 剩余 {remaining}";
        }
        var row = Split(bars, ClassicMono(quotaText, 12, color, 500));
        var label = ClassicMono(meter.Label, 11, 0x999999, 500);
        label.Width = 40;
        row.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(bars, 1);
        Grid.SetColumn((FrameworkElement)row.Children[1], 2);
        row.Children.Add(label);
        row.Height = 16;
        string heading = meter.Label switch { "5h" => "5 小时窗口", "7d" => "7 天窗口", "Month" => "月度窗口", _ => meter.Label };
        string quotaLabel = mode == QuotaDisplayMode.Used ? "已使用" : "剩余";
        var lines = new List<string> { heading, $"Token 用量  {quotaLabel} {quotaText}", time };
        lines.AddRange(meter.Breakdown.Select(p => p.Label + "  " + ClassicQuota.BreakdownText(p.Utilization, mode)));
        ToolTipService.SetToolTip(row, string.Join("\n", lines));
        return row;
    }
}
