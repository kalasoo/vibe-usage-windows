using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;
using VibeUsage.Display;
using Windows.Foundation;
using Color = Windows.UI.Color;

namespace VibeUsage.App.Panel;

/// <summary>
/// The four cards 展开详情 adds (Mac <c>ModernDetailsCards.swift</c>, design
/// 135): 模型分布 and Token 构成, then 终端分布 and 工具分布, 244 × 252
/// each. They count what 近期消耗 counts (period, filters, the selected
/// subscription's tool); each distribution has its own Token / 费用 switch.
/// Rankings, shares, rank colours, ring ticks and number formats come from
/// the display library.
/// </summary>
internal sealed partial class PanelWindow
{
    private enum DetailsPhase { Figures, Loading, Empty, Unavailable }

    private Dimension? openRemainder;
    private FrameworkElement? remainderList;

    private UIElement Details(DateTimeOffset now)
    {
        var figures = model.Figures(now);
        var snapshot = figures.Snapshot;
        var phase = figures.State switch
        {
            FiguresState.Loading => DetailsPhase.Loading,
            FiguresState.Unavailable => DetailsPhase.Unavailable,
            _ => snapshot!.Grid.Slots.Count == 0 ? DetailsPhase.Empty : DetailsPhase.Figures,
        };
        bool stale = figures.State == FiguresState.Faded;
        var g = new Grid { ColumnSpacing = Theme.CardSpacing, RowSpacing = Theme.CardSpacing };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        UIElement Distribution(Dimension d, string title)
        {
            var metric = model.Panel[d];
            return DetailCard(title, metric, snapshot?.Ranking(d, metric), phase, stale, dynamicNames: true, d);
        }
        (UIElement Card, int Row, int Column)[] cards =
        [
            (Distribution(Dimension.Model, "模型分布"), 0, 0),
            (DetailCard("Token 构成", Metric.Tokens, snapshot?.TokenComposition, phase, stale, dynamicNames: false, null), 0, 1),
            (Distribution(Dimension.Terminal, "终端分布"), 1, 0),
            (Distribution(Dimension.Tool, "工具分布"), 1, 1),
        ];
        foreach (var (card, row, column) in cards)
        {
            Grid.SetRow((FrameworkElement)card, row);
            Grid.SetColumn((FrameworkElement)card, column);
            g.Children.Add(card);
        }
        return g;
    }

    /// <summary>One card: title (with the Token / 费用 switch on the distributions), the ring 12 DIP below, then the rows.</summary>
    private UIElement DetailCard(string title, Metric metric, UsageRanking? ranking, DetailsPhase phase, bool stale, bool dynamicNames, Dimension? dimension)
    {
        var figures = phase == DetailsPhase.Figures ? ranking : null;
        var body = new StackPanel { Spacing = 12, Padding = new Thickness(0, 4, 0, 0), Height = 252 - 2 * Theme.CardPadding - 20 - 8, Opacity = stale ? 0.38 : 1 };
        body.Children.Add(DistributionRing(figures, metric, phase));
        var rows = new StackPanel();
        if (figures != null)
        {
            foreach (var row in figures.Listed) rows.Children.Add(DetailRow(row, metric, figures.Total, dynamicNames, null));
            if (dimension is { } d && figures.Collapsed.Count > 0) rows.Children.Add(RemainderRow(figures, metric, d));
        }
        body.Children.Add(rows);
        return CardFrame(title, body, dimension is { } dim ? MetricSwitch(dim, metric) : null);
    }

    /// <summary>The Token / 费用 pair at the right of a distribution card's title, the selected one lit.</summary>
    private FrameworkElement MetricSwitch(Dimension dimension, Metric metric)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, -8, 0) };
        foreach (var option in new[] { Metric.Tokens, Metric.Cost })
        {
            var o = option;
            var chip = Chip(option == Metric.Tokens ? "Token" : "费用", mono: option == Metric.Tokens, on: option == metric,
                $"metric-{dimension}-{option}", () => model.SetMetric(dimension, o));
            if (option == metric) Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(chip, "已选中");
            row.Children.Add(chip);
        }
        return row;
    }

    // -- ring ----------------------------------------------------------------------------------

    private static readonly Color RingOff = Theme.InkC(0.13), RingGap = Theme.InkC(0.07);

    /// <summary>
    /// 72 radial ticks around the total: each share has its run clockwise from
    /// the top in rank order, the last tick of every run left dark as the gap;
    /// without figures every tick is off. The total and its unit in the middle.
    /// </summary>
    private static Grid DistributionRing(UsageRanking? figures, Metric metric, DetailsPhase phase)
    {
        const double size = 88, inner = 34, outer = 43, lw = 1.7;
        var g = new Grid { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center };
        var c = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        var owners = figures?.RingTicks ?? new int?[72];
        var colors = figures == null ? [] : figures.Top.Select(r => RankColor(r.Color)).Append(RankColor(Display.RankColor.Gray)).ToArray();
        for (int i = 0; i < 72; i++)
        {
            double a = (i + 0.5) / 72 * 2 * Math.PI;
            double dx = Math.Sin(a), dy = -Math.Cos(a);
            var color = owners[i] is int owner && owner < colors.Length ? colors[owner] : figures == null ? RingOff : RingGap;
            c.Children.Add(new Line
            {
                X1 = size / 2 + dx * inner, Y1 = size / 2 + dy * inner, X2 = size / 2 + dx * outer, Y2 = size / 2 + dy * outer,
                Stroke = Theme.Solid(color), StrokeThickness = lw,
            });
        }
        g.Children.Add(c);
        var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // 13 DIP; a figure wider than 56 DIP shrinks (to 75 % at most) rather than reach the ticks.
        FrameworkElement Value(string text, Brush brush, double opacity = 1)
        {
            var probe = Theme.T(text, 13, Face.Mono, Wt.Medium);
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double scale = probe.DesiredSize.Width <= 56 ? 1 : Math.Max(0.75, 56 / probe.DesiredSize.Width);
            var tb = Theme.T(text, 13 * scale, Face.Mono, Wt.Medium, brush);
            var box = Sized(Theme.AtBaseline(tb, Theme.BaselineIn(16, (13 * scale, Face.Mono)), HorizontalAlignment.Center), 16);
            box.Opacity = opacity;
            return box;
        }
        switch (phase)
        {
            case DetailsPhase.Figures:
                center.Children.Add(Value(DetailsFormat.Center(figures?.Total ?? 0, metric), Theme.Text));
                break;
            case DetailsPhase.Loading:
                var placeholder = new Grid { Height = 16 };
                placeholder.Children.Add(new Border { Width = 44, Height = 10, CornerRadius = new CornerRadius(3), Background = Theme.Placeholder, VerticalAlignment = VerticalAlignment.Center });
                center.Children.Add(placeholder);
                break;
            case DetailsPhase.Empty:
                center.Children.Add(Value(DetailsFormat.Center(0, metric), Theme.Text, 0.3));
                break;
            default:
                center.Children.Add(Value("—", Theme.Secondary));
                break;
        }
        var unit = Theme.T(metric == Metric.Tokens ? "Token" : "费用", 11, metric == Metric.Tokens ? Face.Mono : Face.Text, Wt.Regular, Theme.Secondary);
        center.Children.Add(Sized(Theme.AtBaseline(unit, Theme.BaselineIn(14, (11, metric == Metric.Tokens ? Face.Mono : Face.Text)), HorizontalAlignment.Center), 14));
        g.Children.Add(center);
        return g;
    }

    private static Color RankColor(Display.RankColor color) => color switch
    {
        Display.RankColor.Blue => Theme.RankBlue,
        Display.RankColor.Teal => Theme.RankTeal,
        Display.RankColor.Magenta => Theme.RankMagenta,
        _ => Theme.RankGray,
    };

    // -- rows ----------------------------------------------------------------------------------

    /// <summary>A ranked row: a 7 DIP swatch, the name (truncated in the middle when long), the value, the share in 32 DIP.</summary>
    private static Grid DetailRow(RankingRow row, Metric metric, double cardTotal, bool dynamicNames, Color? swatch)
    {
        var g = DetailRowLayout(swatch ?? RankColor(row.Color), Theme.Block(Theme.R(row.Name, 13, Face.Text, Wt.Medium)),
            DetailsFormat.Value(row.Value, metric, cardTotal), row.Share, dynamicNames, Theme.Text);
        if (dynamicNames) ToolTipService.SetToolTip(g, row.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(g, $"{row.Name} {DetailsFormat.Value(row.Value, metric, cardTotal)} {DetailsFormat.Share(row.Share)}");
        return g;
    }

    private static Grid DetailRowLayout(Color swatch, TextBlock name, string value, double share, bool middle, Brush brush)
    {
        var g = new Grid { Height = 22, Background = Theme.Transparent };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        double baseline = Theme.BaselineIn(22, (13, Face.Text), (13, Face.Mono), (11, Face.Mono));
        g.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(2), Background = Theme.Solid(swatch), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center });
        name.Foreground = brush;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var nameBox = Theme.AtBaseline(middle ? MiddleTruncated(name) : name, baseline);
        nameBox.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(nameBox, 1);
        g.Children.Add(nameBox);
        var v = Theme.AtBaseline(Theme.T(value, 13, Face.Mono, Wt.Medium, brush, -0.26), baseline, HorizontalAlignment.Right);
        Grid.SetColumn(v, 2);
        g.Children.Add(v);
        var s = Theme.AtBaseline(Theme.T(DetailsFormat.Share(share), 11, Face.Mono, Wt.Regular, Theme.Secondary), baseline, HorizontalAlignment.Right);
        Grid.SetColumn(s, 3);
        g.Children.Add(s);
        return g;
    }

    /// <summary>A long model, terminal or tool name truncated in the middle (the distinguishing end stays): head …tail.</summary>
    private static TextBlock MiddleTruncated(TextBlock name)
    {
        string text = string.Concat(name.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(r => r.Text));
        name.TextTrimming = TextTrimming.None;
        name.Loaded += (_, _) => Fit(name, text);
        name.SizeChanged += (_, _) => Fit(name, text);
        return name;
    }

    /// <summary>Fits <paramref name="text"/> in the column by cutting its middle, keeping as much of the head and tail (equally) as fits.</summary>
    private static void Fit(TextBlock tb, string text)
    {
        if (tb.Parent is not FrameworkElement parent || parent.ActualWidth <= 0) return;
        double room = parent.ActualWidth;
        static double Width(string t)
        {
            var probe = Theme.T(t, 13, Face.Text, Wt.Medium);
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }
        string shown = text;
        if (Width(text) > room + 0.5)
        {
            int low = 0, high = text.Length - 1;
            shown = "…";
            while (low <= high)
            {
                int keep = (low + high) / 2;
                int head = (keep + 1) / 2, tail = keep / 2;
                string candidate = text[..head] + "…" + text[^tail..];
                if (Width(candidate) <= room) { shown = candidate; low = keep + 1; }
                else high = keep - 1;
            }
        }
        if (tb.Inlines.Count == 1 && tb.Inlines[0] is Microsoft.UI.Xaml.Documents.Run run && run.Text != shown) run.Text = shown;
    }

    /// <summary>「其余 N 个」: opens the rest of the ranking in a raised list under the row.</summary>
    private Button RemainderRow(UsageRanking figures, Metric metric, Dimension dimension)
    {
        var name = Theme.Block(Theme.R("其余 ", 13, Face.Text, Wt.Medium), Theme.R(figures.Collapsed.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), 13, Face.Mono, Wt.Medium), Theme.R(" 个", 13, Face.Text, Wt.Medium));
        double share = figures.Total > 0 ? figures.RemainderValue / figures.Total : 0;
        var layout = DetailRowLayout(RankColor(Display.RankColor.Gray), name, DetailsFormat.Value(figures.RemainderValue, metric, figures.Total), share, false, Theme.Secondary);
        var b = Bare(layout, "remainder-" + dimension, figures.RemainderLabel ?? "其余", () =>
        {
            openRemainder = openRemainder == dimension ? null : dimension;
            ShellLog.Write($"remainder {dimension} {(openRemainder == null ? "closed" : "opened")}");
            RenderRemainder();
        }, on => { name.Foreground = on ? Theme.Text : Theme.Secondary; });
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (openRemainder == dimension) b.Loaded += (_, _) => RenderRemainder();
        remainderRows[dimension] = (b, figures, metric);
        return b;
    }

    private readonly Dictionary<Dimension, (Button Trigger, UsageRanking Figures, Metric Metric)> remainderRows = [];

    /// <summary>
    /// 135d: the rest of the ranking in a raised list continuing the card's
    /// rows, placed in the part of the scrolling middle that is on screen:
    /// under the row, above it when it does not fit, a long one scrolls.
    /// A click anywhere outside closes it and still reaches its target.
    /// </summary>
    private void RenderRemainder()
    {
        remainderLayer.Children.Clear();
        remainderList = null;
        if (openRemainder is not { } d || !remainderRows.TryGetValue(d, out var entry) || entry.Trigger.XamlRoot == null) return;
        var (trigger, figures, metric) = entry;
        Rect row, visible;
        try
        {
            row = trigger.TransformToVisual(root).TransformBounds(new Rect(0, 0, trigger.ActualWidth, trigger.ActualHeight));
            visible = scroller.TransformToVisual(root).TransformBounds(new Rect(0, 0, scroller.ActualWidth, scroller.ActualHeight));
        }
        catch (ArgumentException)
        {
            return;
        }
        var frame = PanelLayout.RemainderList(new((float)row.X, (float)row.Y, (float)row.Width, (float)row.Height), figures.Collapsed.Count,
            new((float)visible.X, (float)visible.Y, (float)visible.Width, (float)visible.Height));
        var list = new StackPanel { Padding = new Thickness(9, 5, 9, 5) };
        foreach (var r in figures.Collapsed) list.Children.Add(DetailRow(r, metric, figures.Total, true, RankColor(Display.RankColor.Gray)));
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled };
        var surface = RaisedBlock(scroll, 9, new Thickness(0));
        surface.IsHitTestVisible = true;
        surface.Width = frame.Width;
        surface.Height = frame.Height;
        Canvas.SetLeft(surface, frame.X);
        Canvas.SetTop(surface, frame.Y);
        remainderLayer.Children.Add(surface);
        remainderList = surface;
        Note("remainder", d.ToString());
    }

    /// <summary>A press outside the open list and its row closes the list; the press goes on to its target.</summary>
    private void DismissRemainder(Point at)
    {
        if (openRemainder is not { } d || remainderList is not { } list) return;
        var inList = new Rect(Canvas.GetLeft(list), Canvas.GetTop(list), list.Width, list.Height).Contains(at);
        bool onTrigger = false;
        if (remainderRows.TryGetValue(d, out var entry) && entry.Trigger.XamlRoot != null)
            onTrigger = entry.Trigger.TransformToVisual(root).TransformBounds(new Rect(0, 0, entry.Trigger.ActualWidth, entry.Trigger.ActualHeight)).Contains(at);
        if (inList || onTrigger) return;
        openRemainder = null;
        remainderLayer.Children.Clear();
        remainderList = null;
        ShellLog.Write($"remainder {d} closed (outside)");
    }
}
