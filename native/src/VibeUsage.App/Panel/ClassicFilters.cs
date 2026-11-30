using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VibeUsage.Display;
using Windows.Foundation;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private ClassicDimension? classicDropdown;
    private FrameworkElement? classicAnchor;
    private FrameworkElement? classicFilterRow;
    private DateOnly? classicFrom, classicTo;
    private bool editingClassicDates;
    private double classicListOffset;

    private static string DimensionLabel(ClassicDimension d) => d switch {
        ClassicDimension.Terminal => "终端", ClassicDimension.Tool => "工具", ClassicDimension.Model => "模型", _ => "项目" };
    private static string DimensionIcon(ClassicDimension d) => d switch {
        ClassicDimension.Terminal => "\uE7F4", ClassicDimension.Tool => "\uE756", ClassicDimension.Model => "\uE950", _ => "\uE8B7" };

    private FrameworkElement ClassicControls()
    {
        var periods = Across(1);
        var range = model.Panel.Range;
        var today = DateOnly.FromDateTime(model.Now.LocalDateTime);
        classicFrom ??= today.AddDays(-6);
        classicTo ??= today;
        Button PeriodButton(string name, UsageRange pick)
        {
            bool active = pick.Period == (editingClassicDates ? Period.Custom : range.Period);
            var b = ClassicButton(name, "classic-period-" + name, () => {
                editingClassicDates = pick.Period == Period.Custom;
                if (editingClassicDates || pick == model.Panel.Range) Render();
                else model.SelectPeriod(pick);
            },
                active ? 0xFFFFFFu : 0x808080u, active ? 0x474747u : 0x1A1A1Au, 12, 12);
            b.IsEnabled = !model.ClassicLoading;
            return b;
        }
        foreach (var p in UsageRange.QuickPeriods) periods.Children.Add(PeriodButton(p.Label, p));
        periods.Children.Add(PeriodButton("自定义", new(classicFrom.Value, classicTo.Value)));
        var bar = ClassicBox(periods, new Thickness(2), 0x1A1A1A, 14, stroke: 0);
        bar.HorizontalAlignment = HorizontalAlignment.Left;
        var clear = ClassicButton("清除", "clear", () => { model.ClassicFilters.Clear(); Render(); }, 0xFF6B6B);
        clear.Visibility = model.ClassicFilters.Active ? Visibility.Visible : Visibility.Collapsed;
        var stack = Vertical(8, Split(bar, clear));
        if (editingClassicDates || range.Period == Period.Custom)
        {
            CalendarDatePicker DateField(DateOnly day, Action<DateOnly> set)
            {
                var picker = new CalendarDatePicker { Date = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0))), DateFormat = "{year.full}-{month.integer(2)}-{day.integer(2)}",
                    MinWidth = 0, Width = 146, FontSize = 12, Padding = new Thickness(6, 2, 6, 2) };
                picker.DateChanged += (_, e) => { if (e.NewDate is { } date) set(DateOnly.FromDateTime(date.DateTime)); };
                return picker;
            }
            var apply = ClassicButton("应用", "date-apply", () => model.ApplyClassicRange(new UsageRange(classicFrom.Value, classicTo.Value)),
                0, 0xFFFFFF, 12, 12);
            apply.IsEnabled = !model.ClassicLoading;
            stack.Children.Add(ClassicBox(Split(Across(6, DateField(classicFrom.Value, d => classicFrom = d), ClassicText("–"),
                DateField(classicTo.Value, d => classicTo = d)), apply), new Thickness(8, 4, 8, 4)));
        }
        var buttons = new List<FrameworkElement>();
        foreach (var d in Enum.GetValues<ClassicDimension>())
        {
            var count = model.ClassicFilters[d].Count;
            var value = count > 0 ? $"{count} 项" : "全部";
            var content = Split(Across(4, Icons.Fluent(DimensionIcon(d), 11, ClassicBrush(0x949494)),
                ClassicText(DimensionLabel(d)), ClassicText(value, 12, count > 0 ? 0xDBDBDBu : 0x6B6B6Bu)), ClassicText("⌄", 10));
            bool active = count > 0 || classicDropdown == d;
            var b = Bare(ClassicBox(content, new Thickness(8, 3, 8, 3), active ? 0x292929u : 0x171717u, 14,
                active ? 0x424242u : 0x262626u), "filter-" + d, DimensionLabel(d) + " " + value, () =>
            {
                if (classicDropdown == d) { CloseMenu(); return; }
                classicDropdown = d;
                model.Panel.FilterMenuOpen = true;
                expandedFamilies.Clear();
                classicListOffset = 0;
                Render();
            });
            b.Height = 28;
            b.IsEnabled = model.LoadedBuckets.Count > 0;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (classicDropdown == d)
            {
                classicAnchor = b;
                b.Loaded += RenderClassicDropdown;
            }
            buttons.Add(b);
        }
        classicFilterRow = EqualColumns(8, buttons.ToArray());
        stack.Children.Add(classicFilterRow);
        return stack;
    }

    private void DismissClassicFilter(DependencyObject? target)
    {
        if (classicDropdown == null) return;
        for (var node = target; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == menuLayer || node == classicFilterRow) return;
        // Let the underlying button receive the same click that dismissed the list.
        CloseMenu(redraw: false);
    }

    private void RenderClassicDropdown(object sender, RoutedEventArgs args)
    {
        if (!ReferenceEquals(sender, classicAnchor) || classicDropdown is not { } d || classicAnchor?.XamlRoot == null) return;
        menuLayer.Children.Clear();
        Point anchor;
        try
        {
            anchor = classicAnchor.TransformToVisual(root).TransformPoint(new Point(0, classicAnchor.ActualHeight));
        }
        catch (ArgumentException)
        {
            return;
        }
        var selected = model.ClassicFilters[d];
        var rows = Vertical(2);
        FrameworkElement CheckRow(string title, bool on, bool mixed = false)
        {
            var check = ClassicBox(ClassicText(on ? "✓" : mixed ? "−" : "", 9, 0), new Thickness(1, 0, 0, 0),
                on || mixed ? 0xFFFFFFu : 0x111214u, 3, on || mixed ? 0xFFFFFFu : 0x616161u);
            check.Width = check.Height = 13;
            var face = Split(check, ClassicName(title, 12, on || mixed ? 0xFFFFFFu : 0x9E9E9Eu));
            face.ColumnDefinitions[0].Width = GridLength.Auto;
            face.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            face.ColumnSpacing = 7;
            face.Padding = new Thickness(10, 0, 10, 0);
            face.Height = 28;
            if (on || mixed) face.Background = ClassicBrush(0x1A1A1A);
            return face;
        }
        void Option(string value, string label, double indent)
        {
            var title = label.Length == 0 ? "未知" : label;
            var face = CheckRow(title, selected.Contains(value));
            // Filter values can include personal host or project names. Keep them out of shell.log.
            var b = Bare(face, $"option-{rows.Children.Count}", title, () => {
                if (!selected.Remove(value)) selected.Add(value);
                Render();
            }, tooltip: label);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Margin = new Thickness(indent, 0, 0, 0);
            rows.Children.Add(b);
        }
        if (d == ClassicDimension.Model)
        {
            var names = model.UsageNames ?? new UsageNames();
            foreach (var family in names.FilterGroups(model.LoadedBuckets))
            {
                var all = family.Models.All(selected.Contains);
                var toggle = Bare(CheckRow(family.Label, all, family.Models.Any(selected.Contains)),
                    $"family-{rows.Children.Count}", family.Label, () => {
                    if (all) selected.ExceptWith(family.Models); else selected.UnionWith(family.Models);
                    Render();
                });
                toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
                var expand = ClassicButton(expandedFamilies.Contains(family.Key) ? "⌃" : "⌄", $"expand-{rows.Children.Count}", () => {
                    if (!expandedFamilies.Remove(family.Key)) expandedFamilies.Add(family.Key);
                    Render();
                }, tip: family.Label);
                rows.Children.Add(Split(toggle, expand));
                if (expandedFamilies.Contains(family.Key)) foreach (var name in family.Models) Option(name, name, 19);
            }
        }
        else
        {
            string Display(string v) => d == ClassicDimension.Tool ? model.UsageNames?.ToolName(v) ?? v : v;
            foreach (var v in model.LoadedBuckets.Select(b => ClassicUsage.Value(d, b, model.UsageNames)).Distinct().OrderBy(Display))
                Option(v, Display(v), 0);
        }
        var scroll = new ScrollViewer { Content = rows, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        scroll.Loaded += (_, _) => scroll.ChangeView(null, classicListOffset, null, true);
        scroll.ViewChanged += (_, _) => classicListOffset = scroll.VerticalOffset;
        var list = ClassicBox(scroll, new Thickness(0, 4, 0, 4), 0x111214, 4, 0x2E2E2E);
        list.Width = 240;
        list.Measure(new Size(240, root.ActualHeight));
        var canvas = new Canvas();
        Canvas.SetLeft(list, Math.Clamp(anchor.X + classicAnchor.ActualWidth / 2 - 120, 16, WidthDip - 256));
        Canvas.SetTop(list, Math.Max(4, Math.Min(anchor.Y + 6, root.ActualHeight - list.DesiredSize.Height - 4)));
        canvas.Children.Add(list);
        menuLayer.Children.Add(canvas);
    }
}
