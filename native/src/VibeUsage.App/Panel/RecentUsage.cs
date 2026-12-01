using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Display;
using Windows.Foundation;

namespace VibeUsage.App.Panel;

/// <summary>
/// 近期消耗 (Mac <c>ModernRecentUsage.swift</c>, design 134): the big number
/// and three small rows on the left, the curve on the right, both the card
/// body's 148 DIP. What it shows follows the figures rule shared with the
/// details cards (<see cref="UsageFigures"/>): figures, the previous period
/// faded while a new one loads, loading blocks, or 「—」 after a read without
/// figures; 「暂无数据」 when the period has nothing. Numbers, labels, the
/// curve's points, ticks and hover contents all come from the display
/// library; this file draws them.
/// </summary>
internal sealed partial class PanelWindow
{
    private const double CurveHeight = Theme.CardBodyHeight - 2 - 18;
    private const double AxisHeight = 18;
    private int? hoveredSlot;
    private bool heroHovered, activityHovered;
    private FrameworkElement? usageFloat;
    private readonly UsageNumberRoll usageRoll = new();

    /// <summary>
    /// Hangs a hover block over the panel (root overlay, above every card and
    /// the scroller, never clipped), at (<paramref name="x"/>, <paramref name="y"/>)
    /// from <paramref name="anchor"/>'s top left.
    /// </summary>
    private void ShowUsageFloat(FrameworkElement anchor, double x, double y, FrameworkElement block)
    {
        HideUsageFloat();
        if (anchor.XamlRoot == null) return;
        Point at;
        try
        {
            at = anchor.TransformToVisual(root).TransformPoint(new Point(0, 0));
        }
        catch (ArgumentException)
        {
            return;
        }
        Canvas.SetLeft(block, Math.Round(at.X + x));
        Canvas.SetTop(block, Math.Round(at.Y + y));
        overlay.Children.Add(block);
        usageFloat = block;
    }

    private void HideUsageFloat()
    {
        if (usageFloat != null) overlay.Children.Remove(usageFloat);
        usageFloat = null;
    }

    private UIElement UsageCard(DateTimeOffset now)
    {
        if (!model.IsConfigured)
        {
            usageRoll.Reset();
            return CardFrame("近期消耗", model.Status == null ? new Grid { Height = Theme.CardBodyHeight } : SignInBody());
        }
        var figures = model.Figures(now);
        usageRoll.Begin(model.Panel, model.Panel.EffectiveFilters(model.Enabled), model.UsageAccountGeneration, figures.State, Win32.AnimationsEnabled);
        // Faded figures keep the active time of their own period (134r).
        var activity = figures.State == FiguresState.Faded ? model.ActivityForShown() : model.Activity();
        var body = new Grid { Height = Theme.CardBodyHeight };
        var hero = model.Panel.Hero;
        var units = model.Panel;
        switch (figures.State)
        {
            case FiguresState.Loading:
                body.Children.Add(LoadingNumbers(hero));
                body.Children.Add(Right(LoadingPlot(showsLabel: true)));
                break;
            case FiguresState.Unavailable:
                body.Children.Add(Right(LoadingPlot(showsLabel: false)));
                body.Children.Add(Numbers(new RecentUsageFigures(null, activity.Report?.Summary, units), hero, activity, isEmpty: true, interactive: true));
                break;
            default:
            {
                var snapshot = figures.Snapshot!;
                bool faded = figures.State == FiguresState.Faded;
                var chart = new RecentUsageChart(snapshot, hero, units, activity.Report);
                var shown = new RecentUsageFigures(snapshot.Total, activity.Report?.Summary, units);
                if (chart.IsEmpty && faded)
                {
                    usageRoll.Reset();
                    body.Children.Add(LoadingNumbers(hero));
                    body.Children.Add(Right(LoadingPlot(showsLabel: true)));
                }
                else if (chart.IsEmpty)
                {
                    body.Children.Add(Right(EmptyMessage()));
                    body.Children.Add(Numbers(shown, hero, activity, isEmpty: true, interactive: true));
                }
                else
                {
                    var numbers = Numbers(shown, hero, activity, isEmpty: false, interactive: !faded);
                    numbers.Opacity = faded ? 0.38 : 1;
                    if (hero == Hero.ActiveTime && activity.Report == null && activity.Loading)
                        body.Children.Add(Right(LoadingPlot(showsLabel: true)));
                    else
                        body.Children.Add(Right(Plot(chart, faded)));
                    body.Children.Add(numbers);
                }
                break;
            }
        }
        return CardFrame("近期消耗", body, UsageControls(now));
    }

    private static FrameworkElement Right(FrameworkElement e)
    {
        e.Width = Theme.RightColumnWidth;
        e.HorizontalAlignment = HorizontalAlignment.Left;
        e.VerticalAlignment = VerticalAlignment.Top;
        e.Margin = new Thickness(Theme.LeadingColumnWidth, 0, 0, 0);
        return e;
    }

    // -- numbers (left column) -----------------------------------------------------------------

    /// <summary>
    /// The big number with its caption on top and the small rows at the
    /// bottom, level with the axis: the two other metrics, then AI 工时.
    /// Clicking the big number switches its unit; clicking a metric's row
    /// makes it the big number. AI 工时 is only a figure.
    /// </summary>
    private Grid Numbers(RecentUsageFigures figures, Hero hero, ActivityState activity, bool isEmpty, bool interactive)
    {
        var g = new Grid { Width = Theme.LeadingColumnWidth, Height = Theme.CardBodyHeight, HorizontalAlignment = HorizontalAlignment.Left };
        string? Value(Hero metric) => metric == Hero.ActiveTime ? ActivityValue(figures, activity, RecentRow.ActiveTime) : figures.Text((RecentRow)metric);
        string? heroValue = Value(hero);

        // Big number: drawn in the column (2 DIP left, as the Mac), the button a transparent area over it.
        double heroWidth = 108;
        if (heroValue != null)
        {
            var parts = RecentUsageNumber.Parts(heroValue, dropCents: hero == Hero.Cost);
            var number = BigNumber(parts, isEmpty);
            number.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            heroWidth = Math.Min(Theme.LeadingColumnWidth, Math.Ceiling(number.DesiredSize.Width));
            var displayed = string.Concat(parts.Select(p => p.Role == NumberRole.Fraction ? "." + p.Text : p.Text));
            var roll = hero == Hero.Cost
                ? usageRoll.Read(RecentRow.Cost, displayed, figures.Total?.Cost, Environment.TickCount64) : null;
            var face = RollingNumber.AtBaseline(number, roll, old => BigNumber(RecentUsageNumber.Parts(old), isEmpty),
                37.8, Theme.LeadingColumnWidth, 44);
            g.Children.Add(Theme.At(face, -2, 0));
        }
        else
        {
            g.Children.Add(HeroPlaceholder());
        }
        var heroBox = new Grid { Height = 44, Width = heroWidth, Background = Theme.Transparent, HorizontalAlignment = HorizontalAlignment.Left };
        var heroHover = interactive ? HeroHover(figures, hero, activity, isEmpty) : null;
        void ShowHeroHover()
        {
            if (heroHover is var (primary, secondary) && (primary ?? secondary) != null)
                ShowUsageFloat(g, -2, 47, HoverBlock(primary, secondary));
        }
        var heroButton = Bare(heroBox, "usage-hero", $"{RecentUsageFigures.Label(hero)} {heroValue ?? "加载中"}", model.ToggleHeroUnit, on =>
        {
            if (!interactive || heroHovered == on) return;
            heroHovered = on;
            if (on) ShowHeroHover();
            else HideUsageFloat();
        });
        heroButton.IsEnabled = interactive && !(hero == Hero.ActiveTime && activity.Report == null);
        heroButton.VerticalAlignment = VerticalAlignment.Top;
        g.Children.Add(heroButton);
        g.Children.Add(Theme.At(Theme.AtBaseline(Theme.T(RecentUsageFigures.Label(hero), 11, Face.Text, Wt.Regular, Theme.Secondary),
            44 + Theme.BaselineIn(18, (11, Face.Text))), 0, 0));

        // Small rows.
        var rows = RecentUsageFigures.Rows(hero);
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            double top = Theme.CardBodyHeight - 18 * (rows.Count - i);
            string? value = row switch
            {
                RecentRow.ActiveTime or RecentRow.WorkTime => ActivityValue(figures, activity, row),
                _ => figures.Text(row),
            };
            double? amount = row switch
            {
                RecentRow.Token => figures.Total?.TotalTokens,
                RecentRow.ActiveTime => figures.Activity?.ActiveSeconds,
                RecentRow.WorkTime => figures.Activity?.WorkSeconds,
                _ => null,
            };
            var roll = usageRoll.Read(row, value, amount, Environment.TickCount64);
            var line = RowLabel(RecentUsageFigures.RowLabel(row), value, isEmpty, roll, out var title);
            if (row == RecentRow.WorkTime)
            {
                g.Children.Add(Theme.At(line, 0, top));
                continue;
            }
            var metric = (Hero)row;
            double rowTop = top;
            var b = Bare(line, "usage-row-" + row, $"{RecentUsageFigures.RowLabel(row)} {value ?? "加载中"}", () => _ = model.SetHeroAsync(metric), on =>
            {
                title.Foreground = on && interactive ? Theme.Text : Theme.Secondary;
                if (row != RecentRow.ActiveTime || !interactive || activityHovered == on) return;
                activityHovered = on;
                if (on && activity.Report?.PanelHelp is { Length: > 0 } help) ShowUsageFloat(g, -2, rowTop + 18 - 22 - 27, HoverBlock(null, help));
                else HideUsageFloat();
            });
            b.IsEnabled = interactive;
            g.Children.Add(Theme.At(b, 0, top));
        }

        // A hover that was on before this redraw (or a CI scene's) shows again once laid out.
        if (interactive && (heroHovered || activityHovered))
        {
            bool shown = false;
            g.SizeChanged += (_, _) =>
            {
                if (shown) return;
                shown = true;
                if (heroHovered) ShowHeroHover();
                else if (activityHovered && activity.Report?.PanelHelp is { Length: > 0 } help && rows.Contains(RecentRow.ActiveTime))
                {
                    int index = rows.ToList().IndexOf(RecentRow.ActiveTime);
                    double rowBottom = Theme.CardBodyHeight - 18 * (rows.Count - index) + 18;
                    ShowUsageFloat(g, -2, rowBottom - 22 - 27, HoverBlock(null, help));
                }
            };
        }
        return g;
    }

    /// <summary>A missing active time draws a loading block while it is read; a finished read can show 「—」.</summary>
    private static string? ActivityValue(RecentUsageFigures figures, ActivityState activity, RecentRow row) =>
        activity.Report == null && activity.Loading ? null : figures.Text(row);

    /// <summary>134p: the exact figure and what a click does; for active time, its help line.</summary>
    private static (string? Primary, string? Secondary)? HeroHover(RecentUsageFigures figures, Hero hero, ActivityState activity, bool isEmpty)
    {
        if (hero == Hero.ActiveTime) return activity.Report?.PanelHelp is { Length: > 0 } help ? (null, help) : null;
        if (isEmpty || figures.ExactText(hero) is not { } exact) return null;
        return (exact, figures.UnitHint(hero));
    }

    /// <summary>「$41.20」: the sign 22 / 50 %, the integer 44, the decimals and units 22 / 62 %, JetBrains Mono Light; muted all 30 %.</summary>
    private static TextBlock BigNumber(IReadOnlyList<NumberPart> parts, bool muted = false)
    {
        var tb = Theme.Block();
        Brush Tone(Brush b) => muted ? Theme.Solid(Theme.TextC(0.3)) : b;
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            switch (part.Role)
            {
                case NumberRole.Symbol:
                    tb.Inlines.Add(Theme.R(part.Text, 22, Face.Mono, Wt.Light, Tone(Theme.Tertiary)));
                    tb.Inlines.Add(Theme.Gap(1));
                    break;
                case NumberRole.Integer:
                    tb.Inlines.Add(Theme.R(part.Text, 44, Face.Mono, Wt.Light, Tone(Theme.Text), -2.64));
                    break;
                case NumberRole.Fraction:
                    tb.Inlines.Add(Theme.R(".", 22, Face.Mono, Wt.Light, Tone(Theme.Secondary), -7 * 0.6));
                    tb.Inlines.Add(Theme.R(part.Text, 22, Face.Mono, Wt.Light, Tone(Theme.Secondary), -1.1));
                    break;
                default:
                    tb.Inlines.Add(Theme.Gap(2));
                    tb.Inlines.Add(Theme.R(part.Text, 22, Face.Mono, Wt.Light, Tone(Theme.Secondary)));
                    if (i + 1 < parts.Count && parts[i + 1].Role == NumberRole.Integer) tb.Inlines.Add(Theme.Gap(7));
                    break;
            }
        }
        return tb;
    }

    /// <summary>A small row: 11 DIP label in a 36 DIP column (AI 工时 runs past it), the value 13 medium, or a loading block.</summary>
    private static Grid RowLabel(string label, string? value, bool muted, NumberRoll? roll, out TextBlock title)
    {
        var row = new Grid { Height = 18, Width = Theme.LeadingColumnWidth, Background = Theme.Transparent };
        double baseline = Theme.BaselineIn(18, (11, Face.Text), (13, Face.Mono));
        title = Theme.T(label, 11, Face.Text, Wt.Regular, Theme.Secondary);
        row.Children.Add(Theme.AtBaseline(title, baseline));
        if (value != null)
        {
            TextBlock Words(string text) => Theme.Words(text, 13, 4.5, Face.Mono, Wt.Medium, muted ? Theme.Secondary : Theme.Text);
            var number = RollingNumber.AtBaseline(Words(value), roll, Words, baseline, Theme.LeadingColumnWidth - 46, 18);
            row.Children.Add(Theme.At(number, 46, 0));
        }
        else
        {
            row.Children.Add(Theme.At(new Border { Width = 42, Height = 10, CornerRadius = new CornerRadius(3), Background = Theme.Placeholder }, 46, 4));
        }
        return row;
    }

    /// <summary>134q: a gray block where the big number will be.</summary>
    private static Border HeroPlaceholder() => new()
    {
        Width = 108, Height = 32, CornerRadius = new CornerRadius(6), Background = Theme.Placeholder,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 0, 0),
    };

    private static Grid LoadingNumbers(Hero hero)
    {
        var g = new Grid { Width = Theme.LeadingColumnWidth, Height = Theme.CardBodyHeight, HorizontalAlignment = HorizontalAlignment.Left };
        g.Children.Add(HeroPlaceholder());
        g.Children.Add(Theme.At(Theme.AtBaseline(Theme.T(RecentUsageFigures.Label(hero), 11, Face.Text, Wt.Regular, Theme.Secondary),
            44 + Theme.BaselineIn(18, (11, Face.Text))), 0, 0));
        var rows = RecentUsageFigures.Rows(hero);
        double baseline = Theme.BaselineIn(18, (11, Face.Text), (13, Face.Mono));
        for (int i = 0; i < rows.Count; i++)
        {
            double top = Theme.CardBodyHeight - 18 * (rows.Count - i);
            g.Children.Add(Theme.At(Theme.AtBaseline(Theme.T(RecentUsageFigures.RowLabel(rows[i]), 11, Face.Text, Wt.Regular, Theme.Secondary), baseline), 0, top));
            g.Children.Add(Theme.At(new Border { Width = i == 0 ? 50 : 42, Height = 10, CornerRadius = new CornerRadius(3), Background = Theme.Placeholder }, 46, top + 4));
        }
        return g;
    }

    /// <summary>The dark block a hover shows over a number (134p): the exact figure, then a note in the secondary colour.</summary>
    private static FrameworkElement HoverBlock(string? primary, string? secondary)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Height = 16 };
        double baseline = Theme.BaselineIn(16, (11, Face.Mono), (11, Face.Text));
        if (primary != null) line.Children.Add(Theme.AtBaseline(Theme.T(primary, 11, Face.Mono, Wt.Medium, Theme.Text), baseline));
        if (secondary != null) line.Children.Add(Theme.AtBaseline(Theme.T(secondary, 11, Face.Text, Wt.Regular, Theme.Secondary), baseline));
        return RaisedBlock(line, 7, new Thickness(9, 5, 9, 6));
    }

    /// <summary>The menus' and hover blocks' surface: <c>#2A2E34 → #22262B</c>, an 8 % top line, a soft shadow and a dark rim.</summary>
    private static FrameworkElement RaisedBlock(UIElement content, double radius, Thickness padding)
    {
        var g = new Grid { IsHitTestVisible = false };
        var shadowHost = new Grid();
        var bg = new Rectangle { RadiusX = radius, RadiusY = radius, Fill = Theme.VerticalGradient(Theme.BlockTop, Theme.BlockBottom) };
        g.Children.Add(shadowHost);
        g.Children.Add(bg);
        g.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1),
            BorderBrush = Theme.AbsoluteVerticalGradient(Theme.Hex(0xFFFFFF, 0.08), Theme.Hex(0xFFFFFF, 0), 0, radius),
        });
        g.Children.Add(new Border { CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1), BorderBrush = Theme.Solid(Theme.Hex(0x000000, 0.45)) });
        var inner = new Border { Padding = padding, Child = content };
        g.Children.Add(inner);
        Gauges.DropShadow(shadowHost, bg, 22, 8, 0.5f);
        return g;
    }

    // -- curve (right column) ------------------------------------------------------------------

    /// <summary>134s: 「暂无数据」 alone where 「加载中」 sits, centred on the curve's area; no axis, no second line.</summary>
    private static Grid EmptyMessage()
    {
        var g = new Grid { Height = Theme.CardBodyHeight };
        var text = Theme.T("暂无数据", 13, Face.Text, Wt.Regular, Theme.Secondary);
        var holder = new Grid { Height = CurveHeight, VerticalAlignment = VerticalAlignment.Top };
        holder.Children.Add(Theme.AtBaseline(text, Theme.BaselineIn(CurveHeight, (13, Face.Text)), HorizontalAlignment.Center));
        g.Children.Add(holder);
        return g;
    }

    /// <summary>134q: the baseline and 「加载中」 where the curve will be; after a read that brought nothing, only the baseline.</summary>
    private static Grid LoadingPlot(bool showsLabel)
    {
        var g = new Grid { Height = Theme.CardBodyHeight };
        var area = new Grid { Height = CurveHeight, VerticalAlignment = VerticalAlignment.Top };
        area.Children.Add(new Rectangle { Height = 1, Fill = Theme.Rule, VerticalAlignment = VerticalAlignment.Bottom });
        if (showsLabel) area.Children.Add(LoadingLabel());
        g.Children.Add(area);
        return g;
    }

    private static StackPanel LoadingLabel()
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(Icons.Spinner(12));
        label.Children.Add(Theme.T("加载中", 11, Face.Text, Wt.Regular, Theme.Secondary));
        return label;
    }

    /// <summary>
    /// The curve (134a–134d): the peak's label at the top, the dashed peak
    /// line under it, the filled curve with its end dot, two ticks, the axis
    /// labels. The pointer snaps to a slot and shows its figures.
    /// </summary>
    private Grid Plot(RecentUsageChart chart, bool faded)
    {
        const double width = Theme.RightColumnWidth;
        var g = new Grid { Height = Theme.CardBodyHeight };
        var area = new Grid { Height = CurveHeight, Width = width, VerticalAlignment = VerticalAlignment.Top, Background = Theme.Transparent };
        var curve = Curve(chart, width);
        curve.Opacity = faded ? 0.3 : 1;
        // Let the ink extend past the plot without moving its axis or growing the card.
        var ink = new Canvas { IsHitTestVisible = false };
        ink.Children.Add(curve);
        area.Children.Add(ink);
        double peakLabelWidth = 0;
        if (!faded && chart.HasKnownPoints)
        {
            var label = Theme.T(chart.PeakLabel, 11, Face.Mono, Wt.Regular, Theme.Secondary);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            peakLabelWidth = label.DesiredSize.Width;
            area.Children.Add(Theme.At(Theme.AtBaseline(label, 2 + Theme.BaselineIn(12, (11, Face.Mono))), 0, 0));
            area.Children.Add(new Line
            {
                X1 = 0, X2 = width, Y1 = PanelLayout.PeakY, Y2 = PanelLayout.PeakY,
                Stroke = Theme.Solid(Theme.TextC(0.12)), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 },
                IsHitTestVisible = false,
            });
            foreach (var tick in chart.Ticks)
                area.Children.Add(Theme.At(new Rectangle { Width = 1, Height = 4, Fill = Theme.Solid(Theme.TextC(0.2)), IsHitTestVisible = false }, Math.Round(tick.X * width), CurveHeight - 4));
        }
        var hover = new Canvas { Width = width + PanelLayout.HoverRadius, Height = CurveHeight + PanelLayout.HoverRadius, IsHitTestVisible = false };
        var markers = new Canvas { IsHitTestVisible = false };
        markers.Children.Add(hover);
        area.Children.Add(markers);
        if (faded) area.Children.Add(LoadingLabel());
        var peakLabel = new System.Drawing.RectangleF(0, 2, (float)peakLabelWidth, chart.HasKnownPoints ? 12 : 0);
        void Show(int? index)
        {
            hoveredSlot = index;
            hover.Children.Clear();
            HideUsageFloat();
            if (faded || index is not int i || i >= chart.HoverPoints.Count) return;
            if (Marker(hover, chart, i, width, peakLabel) is var (block, x, y)) ShowUsageFloat(area, x, y, block);
        }
        area.PointerMoved += (_, e) =>
        {
            if (faded) return;
            double x = e.GetCurrentPoint(area).Position.X / width;
            int nearest = Enumerable.Range(0, chart.HoverPoints.Count).MinBy(k => Math.Abs(chart.HoverPoints[k].X - x));
            if (chart.HoverPoints.Count > 0 && nearest != hoveredSlot)
            {
                Show(nearest);
                Note("hover curve-slot", "");
            }
        };
        area.PointerExited += (_, _) => Show(null);
        area.PointerCanceled += (_, _) => Show(null);
        if (hoveredSlot != null) area.SizeChanged += (_, _) => Show(hoveredSlot);
        g.Children.Add(area);

        var axis = Axis(chart, width, faded);
        axis.Opacity = faded ? 0.3 : 1;
        axis.Margin = new Thickness(0, CurveHeight + 2, 0, 0);
        g.Children.Add(axis);
        return g;
    }

    /// <summary>9:00 … 11:00 … 13:00 … 现在.</summary>
    private static Grid Axis(RecentUsageChart chart, double width, bool faded)
    {
        var g = new Grid { Height = AxisHeight, Width = width, VerticalAlignment = VerticalAlignment.Top };
        double baseline = Theme.BaselineIn(AxisHeight, (11, Face.Mono));
        g.Children.Add(Theme.AtBaseline(Theme.Words(chart.StartLabel, 11, 4.4, Face.Mono, Wt.Regular, Theme.Secondary), baseline));
        if (!faded)
        {
            foreach (var tick in chart.Ticks)
            {
                var holder = new Grid { Width = 80, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(tick.X * width - 40, 0, 0, 0) };
                holder.Children.Add(Theme.AtBaseline(Theme.T(tick.Label, 11, Face.Mono, Wt.Regular, Theme.Secondary), baseline, HorizontalAlignment.Center));
                var canvas = new Canvas();
                Canvas.SetLeft(holder, tick.X * width - 40);
                holder.Margin = new Thickness(0);
                canvas.Children.Add(holder);
                g.Children.Add(canvas);
            }
        }
        // 「现在」 and 「今天」 stand out; a past last day reads like the others.
        bool present = chart.EndLabel.Length > 0 && !char.IsDigit(chart.EndLabel[0]);
        var end = present ? Theme.T(chart.EndLabel, 11, Face.Text, Wt.Medium, Theme.Text) : Theme.T(chart.EndLabel, 11, Face.Mono, Wt.Regular, Theme.Secondary);
        g.Children.Add(Theme.AtBaseline(end, present ? Theme.BaselineIn(AxisHeight, (11, Face.Text)) : baseline, HorizontalAlignment.Right));
        return g;
    }

    /// <summary>
    /// The filled curve: a monotone cubic through the slot points (never
    /// overshooting, so it stays under the peak line), a gradient under it,
    /// a 1.5 DIP stroke, the baseline and the end dot.
    /// </summary>
    private static Canvas Curve(RecentUsageChart chart, double width)
    {
        var c = new Canvas { Width = width + PanelLayout.EndDotRadius, Height = CurveHeight + PanelLayout.EndDotRadius, IsHitTestVisible = false };
        c.Children.Add(new Line { X1 = 0, X2 = width, Y1 = CurveHeight - 0.5, Y2 = CurveHeight - 0.5, Stroke = Theme.Solid(Theme.InkC(0.14)), StrokeThickness = 1 });
        var points = chart.Curve.Select(p => new Point(p.X * width, PanelLayout.CurveY(p.Value, chart.Peak, (float)CurveHeight))).ToList();
        if (points.Count == 0) return c;
        double top = points.Min(p => p.Y);
        var fill = Monotone(points);
        fill.Segments.Add(new LineSegment { Point = new Point(points[^1].X, CurveHeight) });
        fill.Segments.Add(new LineSegment { Point = new Point(points[0].X, CurveHeight) });
        fill.IsClosed = true;
        fill.IsFilled = true;
        c.Children.Add(new Path { Data = Geo.Geometry(fill), Fill = Theme.AbsoluteVerticalGradient(Theme.InkC(0.28), Theme.InkC(0.02), top, CurveHeight) });
        var line = Monotone(points);
        line.IsFilled = false;
        c.Children.Add(Geo.Stroke(Geo.Geometry(line), Theme.Solid(Theme.InkC(0.92)), 1.5));
        AddMarker(c, points[^1], PanelLayout.EndDotRadius, new Ellipse { Fill = Theme.Solid(Theme.InkC()) });
        return c;
    }

    private static void AddMarker(Canvas canvas, Point center, float radius, Ellipse marker)
    {
        var bounds = PanelLayout.MarkerBounds(new((float)center.X, (float)center.Y), radius);
        marker.Width = bounds.Width;
        marker.Height = bounds.Height;
        Canvas.SetLeft(marker, bounds.Left);
        Canvas.SetTop(marker, bounds.Top);
        canvas.Children.Add(marker);
    }

    /// <summary>Fritsch–Carlson monotone cubic (the design's <c>pchip</c>) as Bézier segments.</summary>
    private static PathFigure Monotone(IReadOnlyList<Point> p)
    {
        var f = new PathFigure { StartPoint = p[0], IsClosed = false };
        int n = p.Count;
        if (n < 2) return f;
        var slopes = new double[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            double dx = p[i + 1].X - p[i].X;
            slopes[i] = dx == 0 ? 0 : (p[i + 1].Y - p[i].Y) / dx;
        }
        var t = new double[n];
        t[0] = slopes[0];
        t[n - 1] = slopes[n - 2];
        for (int i = 1; i < n - 1; i++)
        {
            double l = slopes[i - 1], r = slopes[i];
            if (l * r <= 0) { t[i] = 0; continue; }
            double h0 = p[i].X - p[i - 1].X, h1 = p[i + 1].X - p[i].X;
            double w0 = 2 * h1 + h0, w1 = h1 + 2 * h0;
            t[i] = (w0 + w1) / (w0 / l + w1 / r);
        }
        for (int i = 0; i < n - 1; i++)
        {
            double h = (p[i + 1].X - p[i].X) / 3;
            f.Segments.Add(new BezierSegment
            {
                Point1 = new Point(p[i].X + h, p[i].Y + t[i] * h),
                Point2 = new Point(p[i + 1].X - h, p[i + 1].Y - t[i + 1] * h),
                Point3 = p[i + 1],
            });
        }
        return f;
    }

    /// <summary>The hovered slot: a line down to the axis and a ringed point on the curve; returns its figures' block and where it goes in the plot.</summary>
    private static (FrameworkElement Block, double X, double Y)? Marker(Canvas c, RecentUsageChart chart, int index, double width, System.Drawing.RectangleF peakLabel)
    {
        var point = chart.HoverPoints[index];
        double x = point.X * width;
        double y = PanelLayout.CurveY(point.Value, chart.Peak, (float)CurveHeight);
        if (point.IsKnown)
        {
            var rule = new Rectangle { Width = 1, Height = Math.Max(0, CurveHeight - y), Fill = Theme.Solid(Theme.TextC(0.3)) };
            Canvas.SetLeft(rule, x - 0.5);
            Canvas.SetTop(rule, y);
            c.Children.Add(rule);
            AddMarker(c, new Point(x, y), PanelLayout.HoverRadius, new Ellipse { Fill = Theme.Solid(Theme.MarkerFill), Stroke = Theme.Solid(Theme.InkC()), StrokeThickness = 1.5 });
        }
        if (index >= chart.Tooltips.Count) return null;
        var tip = chart.Tooltips[index];
        FrameworkElement block;
        double left, top;
        if (tip.Value is { } value)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 22 };
            double baseline = Theme.BaselineIn(22, (11, Face.Mono));
            line.Children.Add(Theme.AtBaseline(Theme.Words(tip.Period, 11, 4.4, Face.Mono, Wt.Regular, Theme.Secondary), baseline));
            line.Children.Add(Theme.AtBaseline(Theme.T(value, 11, Face.Mono, Wt.Medium, Theme.Text), baseline));
            block = RaisedBlock(line, 6, new Thickness(8, 0, 8, 0));
            block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = block.DesiredSize;
            var origin = PanelLayout.CostTooltip(new System.Drawing.PointF((float)x, (float)y), new System.Drawing.SizeF((float)size.Width, (float)size.Height), (float)width, peakLabel);
            (left, top) = (origin.X, origin.Y);
        }
        else
        {
            var table = new StackPanel { Spacing = 2 };
            table.Children.Add(Sized(Theme.AtBaseline(Theme.T(tip.Period, 11, Face.Mono, Wt.Medium, Theme.Text), Theme.BaselineIn(16, (11, Face.Mono))), 16));
            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            double baseline = Theme.BaselineIn(16, (11, Face.Text), (11, Face.Mono));
            for (int r = 0; r < tip.Rows.Count; r++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
                var l = Theme.AtBaseline(Theme.T(tip.Rows[r].Label, 11, Face.Text, Wt.Regular, Theme.Secondary), baseline);
                var v = Theme.AtBaseline(Theme.T(tip.Rows[r].Value, 11, Face.Mono, Wt.Regular, Theme.Text), baseline, HorizontalAlignment.Right);
                Grid.SetRow(l, r);
                Grid.SetRow(v, r);
                Grid.SetColumn(v, 1);
                grid.Children.Add(l);
                grid.Children.Add(v);
            }
            table.Children.Add(grid);
            block = RaisedBlock(table, 8, new Thickness(10, 7, 10, 8));
            block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = block.DesiredSize.Width;
            (left, top) = (x > width / 2 ? x - 14 - w : x + 14, -4);
        }
        return (block, left, top);
    }
}
