using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;
using VibeUsage.Display;
using Windows.Foundation;

namespace VibeUsage.App.Panel;

/// <summary>
/// 近期消耗's title row and filter menu (Mac <c>ModernUsageFilters.swift</c>,
/// design 134e–134k). A lit chip is a condition in effect — the quick period,
/// the custom dates, each filter (「Codex +1」) — then the filter icon. The
/// menu is drawn on the panel's popup layer so it can hang over the next
/// card and the footer; it closes on a click outside, Esc (the first Esc
/// closes only the menu), a period choice, 「应用」, 「清除筛选」 and every
/// real open. Values and chips come from the display library.
/// </summary>
internal sealed partial class PanelWindow
{
    private const double MenuWidth = 186, MenuPadding = 6, MenuRow = 26, MenuInset = 8;
    private const double MenuHeight = MenuPadding * 2 + MenuRow * 4 + 7 + 24;
    private static readonly string[] Submenus = ["time", "terminal", "tool", "model"];
    private string? submenu;
    private (DateOnly From, DateOnly To)? customDraft;
    /// <summary>What is typed in the date fields, kept while the menu is rebuilt (an update arriving mid-typing).</summary>
    private readonly Dictionary<string, string> dateText = [];
    private readonly HashSet<string> expandedFamilies = [];
    private FrameworkElement? filterButton;
    private readonly Grid popups = new();
    private readonly Grid menuLayer = new();
    private readonly Canvas remainderLayer = new();

    // -- title row ---------------------------------------------------------------------------

    private FrameworkElement UsageControls(DateTimeOffset now)
    {
        var chips = model.Panel.Chips(model.Enabled, model.UsageNames);
        // With many conditions the quick periods not in effect step aside (the time submenu still has them).
        var full = Conditions(chips);
        full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double room = Theme.PanelWidth - 2 * Theme.CardInset - 2 * Theme.CardPadding - 64 - 26 + 7;
        var conditions = full.DesiredSize.Width <= room ? full : Conditions(chips, room);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, -7, 0) };
        row.Children.Add(conditions);
        row.Children.Add(FilterButton());
        return row;
    }

    private StackPanel Conditions(FilterChips chips, double? room = null)
    {
        bool allPeriods = room == null;
        var range = model.Panel.Range;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var periods = UsageRange.QuickPeriods.Where(p => allPeriods || p == range).ToArray();
        foreach (var p in periods)
        {
            var period = p;
            row.Children.Add(Chip(p.Label, mono: p.Period != Period.Today, on: range == p, "period-" + p.Label, () => SelectPeriod(period)));
        }
        bool hasConditions = range.Period == Period.Custom || chips.Chips.Count > 0;
        if (periods.Length > 0 && (allPeriods || hasConditions))
            row.Children.Add(new Rectangle { Width = 1, Height = 12, Fill = Theme.Solid(Theme.TextC(0.16)), Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        if (range.Period == Period.Custom)
            row.Children.Add(Chip(range.ChipLabel, mono: true, on: true, "chip-custom", () => OpenMenu("time")));
        double chipWidth = 140;
        if (room is { } available && chips.Chips.Count > 0)
        {
            row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            chipWidth = Math.Min(chipWidth, (available - row.DesiredSize.Width) / chips.Chips.Count - row.Spacing);
        }
        foreach (var chip in chips.Chips)
        {
            string sub = chip.Dimension switch { Dimension.Terminal => "terminal", Dimension.Tool => "tool", _ => "model" };
            var b = Chip(chip.Title, mono: false, on: true, "chip-" + sub, () => OpenMenu(sub), filter: true);
            ToolTipService.SetToolTip(b, chip.Title);
            if (!allPeriods) b.MaxWidth = chipWidth;
            row.Children.Add(b);
        }
        return row;
    }

    private void SelectPeriod(UsageRange range)
    {
        var watch = options.RectFile == null ? null : System.Diagnostics.Stopwatch.StartNew();
        CloseMenu(redraw: model.Panel.Range == range);
        model.SelectPeriod(range);
        if (watch == null) return;
        var state = model.Figures(model.Now).State;
        bool activity = model.Activity().Report != null;
        double drawn = watch.Elapsed.TotalMilliseconds;
        CompositionTarget.Rendered += FirstFrame;
        void FirstFrame(object? sender, RenderedEventArgs args)
        {
            CompositionTarget.Rendered -= FirstFrame;
            ShellLog.Write($"period frame {range.Label} figures={state} activity={activity} drawMs={drawn:F1} renderedMs={watch.Elapsed.TotalMilliseconds:F1}");
        }
    }

    /// <summary>A title-row chip: 20 DIP, 8 DIP padding; lit at 10 % with the primary colour, otherwise secondary and brightening under the pointer.</summary>
    private Button Chip(string title, bool mono, bool on, string key, Action action, bool filter = false)
    {
        var face = mono ? Face.Mono : Face.Text;
        var weight = on ? Wt.Medium : Wt.Regular;
        var brush = on ? Theme.Text : Theme.Secondary;
        double baseline = Theme.BaselineIn(20, (11, face));
        var inside = new Grid { Height = 20 };
        Action<bool>? hover = null;
        if (filter)
            inside.Children.Add(FilterName(title, 11, face, weight, brush, baseline));
        else
        {
            var text = Theme.T(title, 11, face, weight, brush);
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            inside.Children.Add(Theme.AtBaseline(text, baseline));
            if (!on) hover = Lights(Theme.Secondary, b => text.Foreground = b);
        }
        var capsule = new Border { Height = 20, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 0, 8, 0), Child = inside, Background = on ? Theme.Chip : Theme.Transparent };
        return Bare(capsule, key, title, action, hover);
    }

    private static FrameworkElement FilterName(string title, double size, Face face, Wt weight, Brush brush, double baseline) =>
        NameWithTail(title, part =>
        {
            var text = Theme.T(part, size, face, weight, brush);
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            return Theme.AtBaseline(text, baseline);
        });

    private Button FilterButton()
    {
        bool open = model.Panel.FilterMenuOpen;
        var brush = open ? Theme.Text : Theme.Secondary;
        var icon = FilterIcon(brush);
        var capsule = new Border { Width = 26, Height = 20, CornerRadius = new CornerRadius(10), Child = icon, Background = open ? Theme.Chip : Theme.Transparent };
        var b = Bare(capsule, "filter", "筛选", () =>
        {
            if (model.Panel.FilterMenuOpen) CloseMenu();
            else OpenMenu(null);
        }, open ? null : Lights(Theme.Secondary, x => QuotaIcons.Paint(icon, x)), "筛选");
        filterButton = b;
        if (open) b.Loaded += (_, _) => RenderMenu();
        return b;
    }

    /// <summary>SF "line.3.horizontal.decrease" at 12 pt: three lines that shorten downwards.</summary>
    private static Canvas FilterIcon(Brush brush)
    {
        var c = new Canvas { Width = 14, Height = 20, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (y, w) in new[] { (6.4, 12.4), (10.0, 8.2), (13.6, 4.0) })
            c.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, 7 - w / 2, y, 7 + w / 2, y)), brush, 1.2));
        return c;
    }

    // -- menu ------------------------------------------------------------------------------

    private void OpenMenu(string? sub)
    {
        model.Panel.FilterMenuOpen = true;
        submenu = sub;
        customDraft = null;
        dateText.Clear();
        ShellLog.Write($"filter menu open {sub ?? "main"}");
        Render();
    }

    private void CloseMenu(bool redraw = true)
    {
        if (!model.Panel.FilterMenuOpen && classicDropdown == null && menuLayer.Children.Count == 0) return;
        model.Panel.FilterMenuOpen = false;
        classicDropdown = null;
        classicAnchor = null;
        submenu = null;
        customDraft = null;
        dateText.Clear();
        menuLayer.Children.Clear();
        if (redraw) Render(usageOnly: true);
    }

    /// <summary>Draws the open menu under the filter icon (right edges aligned), the submenu 4 DIP to its left, inside the panel.</summary>
    private void RenderMenu()
    {
        menuLayer.Children.Clear();
        if (!model.Panel.FilterMenuOpen || filterButton?.XamlRoot == null) return;
        Rect anchor;
        try
        {
            anchor = filterButton.TransformToVisual(root).TransformBounds(new Rect(0, 0, filterButton.ActualWidth, filterButton.ActualHeight));
        }
        catch (ArgumentException)
        {
            return;
        }
        double w = root.ActualWidth, h = root.ActualHeight;
        double x = Math.Min(Math.Max(anchor.Right - MenuWidth, MenuInset), w - MenuInset - MenuWidth);
        double y = Math.Max(MenuInset, Math.Min(anchor.Top + 24, h - MenuInset - MenuHeight));

        // A click outside closes the menu (and goes no further).
        var catcher = new Grid { Background = Theme.Transparent };
        catcher.PointerPressed += (_, e) => { e.Handled = true; CloseMenu(); };
        menuLayer.Children.Add(catcher);
        var canvas = new Canvas();
        var main = MainMenu();
        Canvas.SetLeft(main, x);
        Canvas.SetTop(main, y);
        canvas.Children.Add(main);
        if (submenu is string sub)
        {
            var list = Submenu(sub, out double subWidth);
            list.Measure(new Size(subWidth, double.PositiveInfinity));
            double listHeight = Math.Min(list.DesiredSize.Height, h - 2 * MenuInset);
            double sy = Math.Max(MenuInset, Math.Min(y + MenuRow * Array.IndexOf(Submenus, sub), h - MenuInset - listHeight));
            double sx = Math.Max(MenuInset, x - 4 - subWidth);
            var scroll = new ScrollViewer
            {
                Content = list, Width = subWidth, Height = listHeight,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled,
            };
            var holder = MenuSurface(scroll, subWidth, listHeight);
            Canvas.SetLeft(holder, sx);
            Canvas.SetTop(holder, sy);
            canvas.Children.Add(holder);
        }
        menuLayer.Children.Add(canvas);
        Note("menu", submenu ?? "main");
    }

    private static FrameworkElement MenuSurface(UIElement content, double width, double height)
    {
        var surface = RaisedBlock(content, 10, new Thickness(0));
        surface.IsHitTestVisible = true;
        surface.Width = width;
        surface.Height = height;
        return surface;
    }

    /// <summary>时间 / 终端 / 工具 / 模型, a rule, 「清除筛选」.</summary>
    private FrameworkElement MainMenu()
    {
        var chips = model.Panel.Chips(model.Enabled, model.UsageNames);
        var range = model.Panel.Range;
        var stack = new StackPanel { Padding = new Thickness(MenuPadding), Width = MenuWidth };
        foreach (var sub in Submenus)
        {
            (string text, bool set, bool mono) = sub switch
            {
                "time" => (range.Period == Period.Custom ? range.ChipLabel : range.Label, true, range.Period != Period.Today),
                "tool" when chips.LockedTool is { } locked => (locked, true, false),
                _ => chips.Chips.FirstOrDefault(c => c.Dimension == Dim(sub)) is { } chip ? (chip.Title, true, false) : ("全部", false, false),
            };
            bool isLocked = sub == "tool" && chips.LockedTool != null;
            stack.Children.Add(MainRow(sub, text, set, mono, isLocked));
        }
        stack.Children.Add(new Rectangle { Height = 1, Fill = Theme.Rule, Margin = new Thickness(8, 3, 8, 3) });
        var clear = new Grid { Height = 24 };
        clear.Children.Add(Theme.AtBaseline(Theme.T("清除筛选", 13, Face.Text, Wt.Regular, Theme.Secondary), Theme.BaselineIn(24, (13, Face.Text))));
        stack.Children.Add(MenuRowButton(clear, 24, 8, false, "menu-clear", "清除筛选", () =>
        {
            model.SetFilters(new());
            ShellLog.Write("usage filters cleared");
            CloseMenu();
        }));
        var surface = MenuSurface(stack, MenuWidth, MenuHeight);
        return surface;
    }

    private static Dimension Dim(string sub) => sub switch { "terminal" => Dimension.Terminal, "tool" => Dimension.Tool, _ => Dimension.Model };

    private static string MenuTitle(string sub) => sub switch { "time" => "时间", "terminal" => "终端", "tool" => "工具", _ => "模型" };

    private Button MainRow(string sub, string value, bool set, bool mono, bool isLocked)
    {
        var g = new Grid { Height = MenuRow };
        double baseline = Theme.BaselineIn(MenuRow, (11, Face.Text), (13, mono ? Face.Mono : Face.Text));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(Theme.AtBaseline(Theme.T(MenuTitle(sub), 11, Face.Text, Wt.Regular, Theme.Secondary), baseline));
        var v = FilterName(value, 13, mono ? Face.Mono : Face.Text, set ? Wt.Medium : Wt.Regular, set ? Theme.Text : Theme.Strong, baseline);
        v.MaxWidth = MenuWidth - 2 * MenuPadding - 16 - 30 - 16;
        line.Children.Add(v);
        g.Children.Add(line);
        if (!isLocked)
        {
            var chevron = QuotaIcons.ChevronRight(Theme.Secondary);
            chevron.HorizontalAlignment = HorizontalAlignment.Right;
            g.Children.Add(chevron);
        }
        var b = MenuRowButton(g, MenuRow, 8, submenu == sub, "menu-" + sub, $"{MenuTitle(sub)} {value}", () =>
        {
            submenu = submenu == sub ? null : sub;
            customDraft = null;
            ShellLog.Write($"filter menu {submenu ?? "main"}");
            RenderMenu();
        });
        b.IsEnabled = !isLocked;
        if (sub != "time" && set) ToolTipService.SetToolTip(g, value);
        return b;
    }

    /// <summary>A menu row: 8 DIP padding, 6 DIP corners, 8 % under the pointer or while its submenu is open.</summary>
    private Button MenuRowButton(FrameworkElement content, double height, double leading, bool highlighted, string key, string name, Action action)
    {
        var band = new Border { CornerRadius = new CornerRadius(6), Background = Theme.Solid(Theme.TextC(0.08)), Opacity = highlighted ? 1 : 0 };
        var g = new Grid { Height = height, Background = Theme.Transparent, Width = double.NaN };
        g.Children.Add(band);
        content.Margin = new Thickness(leading, 0, 8, 0);
        g.Children.Add(content);
        var b = Bare(g, key, name, action, on => band.Opacity = on || highlighted ? 1 : 0);
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        return b;
    }

    // -- submenus --------------------------------------------------------------------------

    private FrameworkElement Submenu(string sub, out double width)
    {
        width = sub switch { "time" => 204, "terminal" => 184, "tool" => 150, _ => 184 };
        var stack = new StackPanel { Padding = new Thickness(MenuPadding), Width = width };
        var filters = model.Panel.Filters;
        var buckets = model.LoadedBuckets;
        var names = model.UsageNames;
        switch (sub)
        {
            case "time":
                TimeList(stack);
                break;
            case "terminal":
            {
                stack.Children.Add(LampRow("全部", filters.Hostnames.Count == 0 ? FamilySelection.On : FamilySelection.Off, false, 8, "lamp-terminal-all",
                    () => SetFilters(new(filters.Sources, filters.Models, []))));
                foreach (var host in buckets.Select(b => b.Hostname).Distinct().OrderBy(h => h, Reading))
                {
                    var value = host;
                    var row = LampRow(host.Length == 0 ? "未知" : host, filters.Hostnames.Contains(host) ? FamilySelection.On : FamilySelection.Off, false, 8,
                        "lamp-terminal-" + host, () => SetFilters(new(filters.Sources, filters.Models, Toggle(filters.Hostnames, value))));
                    ToolTipService.SetToolTip(row, host.Length == 0 ? "未知" : host);
                    stack.Children.Add(row);
                }
                break;
            }
            case "tool":
            {
                stack.Children.Add(LampRow("全部", filters.Sources.Count == 0 ? FamilySelection.On : FamilySelection.Off, false, 8, "lamp-tool-all",
                    () => SetFilters(new([], filters.Models, filters.Hostnames))));
                foreach (var source in buckets.Select(b => b.Source).Distinct().OrderBy(s => names?.ToolName(s) ?? s, Reading))
                {
                    var value = source;
                    string label = names?.ToolName(source) ?? source;
                    var row = LampRow(label, filters.Sources.Contains(source) ? FamilySelection.On : FamilySelection.Off, false, 8,
                        "lamp-tool-" + source, () => SetFilters(new(Toggle(filters.Sources, value), filters.Models, filters.Hostnames)));
                    ToolTipService.SetToolTip(row, label);
                    stack.Children.Add(row);
                }
                break;
            }
            default:
                ModelList(stack, filters, names ?? new UsageNames(), buckets);
                break;
        }
        return stack;
    }

    private static readonly Comparer<string> Reading = Comparer<string>.Create((a, b) =>
        CultureInfo.CurrentCulture.CompareInfo.Compare(a, b, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase));

    private static IEnumerable<string> Toggle(IReadOnlySet<string> set, string value) =>
        set.Contains(value) ? set.Where(v => v != value) : set.Append(value);

    private void SetFilters(UsageFilters filters)
    {
        model.SetFilters(filters);
        RenderMenu();
    }

    private void TimeList(StackPanel stack)
    {
        var range = model.Panel.Range;
        bool customOn = customDraft != null || range.Period == Period.Custom;
        foreach (var p in UsageRange.QuickPeriods)
        {
            var period = p;
            stack.Children.Add(LampRow(p.Label, !customOn && range == p ? FamilySelection.On : FamilySelection.Off, p.Period != Period.Today, 8,
                "lamp-period-" + p.Label, () => SelectPeriod(period)));
        }
        stack.Children.Add(LampRow("自定义日期", customOn ? FamilySelection.On : FamilySelection.Off, false, 8, "lamp-custom", () =>
        {
            customDraft = CurrentCustom();
            RenderMenu();
        }));
        if (customOn) stack.Children.Add(CustomDates());
    }

    /// <summary>The custom range in effect, or the last 7 days when none was picked.</summary>
    private (DateOnly From, DateOnly To) CurrentCustom()
    {
        var range = model.Panel.Range;
        if (range.From is { } from && range.To is { } to) return (from, to);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(model.Now, model.Zone).DateTime);
        return (today.AddDays(-6), today);
    }

    /// <summary>134h: the two dates and 「应用」; drafts until 「应用」, which counts through the whole last day.</summary>
    private FrameworkElement CustomDates()
    {
        var draft = customDraft ?? CurrentCustom();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(model.Now, model.Zone).DateTime);
        var panel = new StackPanel { Margin = new Thickness(8, 2, 8, 4) };
        var fields = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        fields.Children.Add(DateField(draft.From, today, "date-from", d => customDraft = (d, (customDraft ?? draft).To)));
        fields.Children.Add(Sized(Theme.AtBaseline(Theme.T("–", 11, Face.Text, Wt.Regular, Theme.Secondary), Theme.BaselineIn(22, (11, Face.Text))), 22));
        fields.Children.Add(DateField(draft.To, today, "date-to", d => customDraft = ((customDraft ?? draft).From, d)));
        panel.Children.Add(fields);
        var label = Theme.T("应用", 11, Face.Text, Wt.SemiBold, Theme.Solid(Theme.Hex(0x16191C)));
        var inside = new Grid { Height = 22 };
        inside.Children.Add(Theme.AtBaseline(label, Theme.BaselineIn(22, (11, Face.Text))));
        var pill = new Border { Height = 22, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), Background = Theme.Text, Child = inside };
        var apply = Bare(pill, "date-apply", "应用", () =>
        {
            var (from, to) = customDraft ?? draft;
            SelectPeriod(new UsageRange(from, to));
        });
        apply.HorizontalAlignment = HorizontalAlignment.Right;
        apply.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(apply);
        return panel;
    }

    /// <summary>
    /// The panel does not take the keyboard when clicked (it would steal it
    /// from the user's window); a date field needs it, so pressing one brings
    /// the panel forward (the click is the user's input, which Windows allows).
    /// </summary>
    private void TakeKeyboard()
    {
        if (Win32.GetForegroundWindow() == Hwnd) return;
        bool ok = Win32.SetForegroundWindow(Hwnd);
        ShellLog.Write($"date field took the keyboard ok={ok}");
    }

    /// <summary>A date typed as yyyy-MM-dd, or stepped a day at a time with ↑ ↓; never after today. Half-typed text and the keyboard survive a rebuild.</summary>
    private FrameworkElement DateField(DateOnly date, DateOnly today, string key, Action<DateOnly> changed)
    {
        var (family, weight) = Theme.Font(Face.Mono, Wt.Regular);
        var box = new TextBox
        {
            Text = dateText.TryGetValue(key, out var typed) ? typed : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FontFamily = family, FontWeight = weight, FontSize = 11,
            Foreground = Theme.Text, Background = Theme.Solid(Theme.TextC(0.08)),
            BorderThickness = new Thickness(0), Padding = new Thickness(5, 3, 2, 0), MinHeight = 0, MinWidth = 0,
            Width = 64 + 14, Height = 22, CornerRadius = new CornerRadius(6), IsTextScaleFactorEnabled = false,
            IsSpellCheckEnabled = false, TextWrapping = TextWrapping.NoWrap,
        };
        foreach (var state in new[] { "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackground" })
            box.Resources[state] = Theme.Solid(Theme.TextC(0.08));
        foreach (var state in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            box.Resources[state] = Theme.Transparent;
        foreach (var state in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" })
            box.Resources[state] = Theme.Text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, key == "date-from" ? "开始日期" : "结束日期");
        void Commit()
        {
            if (DateOnly.TryParseExact(box.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                if (d > today) d = today;
                date = d;
                changed(d);
            }
            box.Text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            dateText[key] = box.Text;
        }
        box.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => TakeKeyboard()), true);
        box.TextChanged += (_, _) => dateText[key] = box.Text;
        box.GotFocus += (_, _) => box.SelectionStart = box.Text.Length;
        Focusable(box, key);
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; }
            else if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
            {
                Commit();
                var next = date.AddDays(e.Key == Windows.System.VirtualKey.Up ? 1 : -1);
                if (next <= today)
                {
                    date = next;
                    changed(next);
                    box.Text = next.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                e.Handled = true;
            }
        };
        return box;
    }

    private void ModelList(StackPanel stack, UsageFilters filters, UsageNames names, IReadOnlyList<UsageBucket> buckets)
    {
        stack.Children.Add(LampRow("全部", filters.Models.Count == 0 ? FamilySelection.On : FamilySelection.Off, false, 8, "lamp-model-all",
            () => SetFilters(new(filters.Sources, [], filters.Hostnames))));
        foreach (var group in names.FilterGroups(buckets))
        {
            var g = group;
            bool expanded = expandedFamilies.Contains(group.Key);
            var row = new Grid();
            var choice = LampRow(group.Label, group.Selection(filters), false, 8, "lamp-family-" + group.Key,
                () => SetFilters(g.Toggle(filters)), trailing: 26);
            ToolTipService.SetToolTip(choice, group.Label);
            row.Children.Add(choice);
            var chevron = expanded ? Icons.Chevron(false, Theme.Secondary, 6.4) : QuotaIcons.ChevronRight(Theme.Secondary);
            var box = new Grid { Width = 26, Height = MenuRow, Background = Theme.Transparent };
            chevron.HorizontalAlignment = HorizontalAlignment.Center;
            box.Children.Add(chevron);
            var open = Bare(box, "family-" + group.Key, (expanded ? "收起 " : "展开 ") + group.Label, () =>
            {
                if (!expandedFamilies.Remove(g.Key)) expandedFamilies.Add(g.Key);
                RenderMenu();
            });
            open.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(open);
            stack.Children.Add(row);
            if (!expanded) continue;
            foreach (var name in group.Models)
            {
                var value = name;
                var item = LampRow(name.Length == 0 ? "未知" : name, filters.Models.Contains(name) ? FamilySelection.On : FamilySelection.Off, false, 28,
                    "lamp-model-" + name, () => SetFilters(new(filters.Sources, Toggle(filters.Models, value), filters.Hostnames)));
                ToolTipService.SetToolTip(item, name);
                stack.Children.Add(item);
            }
        }
    }

    /// <summary>A choice with its lamp: lit when chosen, a short bar when part of a family is chosen (134k).</summary>
    private Button LampRow(string title, FamilySelection state, bool mono, double indent, string key, Action action, double trailing = 0)
    {
        var face = mono ? Face.Mono : Face.Text;
        var label = FilterName(title, 13, face, state == FamilySelection.Off ? Wt.Regular : Wt.Medium,
            state == FamilySelection.Off ? Theme.Strong : Theme.Text, Theme.BaselineIn(MenuRow, (13, face)));
        label.Margin = new Thickness(0, 0, trailing, 0);
        var line = Split(MenuLamp(state), label);
        line.Height = MenuRow;
        line.ColumnDefinitions[0].Width = GridLength.Auto;
        line.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        line.ColumnSpacing = 8;
        var b = MenuRowButton(line, MenuRow, indent, false, key, title, action);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(b, state switch { FamilySelection.On => "已选", FamilySelection.Mixed => "部分已选", _ => "" });
        return b;
    }

    private static FrameworkElement MenuLamp(FamilySelection state)
    {
        if (state != FamilySelection.Mixed) return Icons.Lamp(state == FamilySelection.On);
        var g = Icons.Lamp(false);
        g.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Theme.Solid(Theme.Well), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        g.Children.Add(new Border { Width = 6, Height = 2, CornerRadius = new CornerRadius(1), Background = Theme.Solid(Theme.Hex(0xC9CDD1)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return g;
    }
}
