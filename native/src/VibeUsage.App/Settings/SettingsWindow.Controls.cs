using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Panel;
using VibeUsage.App.Shell;
using Windows.Foundation;

namespace VibeUsage.App.Settings;

/// <summary>
/// The settings window's building blocks, values from Mac
/// <c>SettingsTheme.modern</c>: the panel's card, 36 DIP rows under a 1 DIP
/// rule slot, group titles, the 30 × 18 switch, 24 DIP pill buttons, the
/// period-chip segments, the 24 DIP inset field, 6 DIP status dots. No
/// green and no red buttons: on and fine are lit, amber needs the user, red
/// is an error.
/// </summary>
internal sealed partial class SettingsWindow
{
    private static readonly SolidColorBrush Inset = Theme.Solid(Theme.TextC(0.08));
    private static readonly SolidColorBrush StrongLine = Theme.Solid(Theme.TextC(0.45));

    // -- text ---------------------------------------------------------------------------------------

    /// <summary>A text in its own line box (CoreText metrics), the baseline where the Mac puts it; centre it in its row.</summary>
    private static Grid TextLine(TextBlock tb, params (double Size, Face Face)[] runs)
    {
        double asc = runs.Max(r => Theme.Ascent(r.Size, r.Face)), desc = runs.Max(r => Theme.Descent(r.Size, r.Face));
        var g = new Grid { Height = Math.Ceiling(asc + desc), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        g.Children.Add(Theme.AtBaseline(tb, asc));
        return g;
    }

    /// <summary>Digit runs in the number face (versions, counts, 「26 分钟前」), the rest in the text face (Mac <c>SettingsNumberText</c>).</summary>
    private static TextBlock NumberText(string text, double size, Wt weight, Brush brush, double numberSize = 11)
    {
        var tb = Theme.Block();
        tb.Foreground = brush;
        foreach (var (part, number) in SettingsRules.Runs(text))
            tb.Inlines.Add(Theme.R(part, number ? numberSize : size, number ? Face.Mono : Face.Text, weight));
        return tb;
    }

    private static Grid NumberLine(string text, double size, Wt weight, Brush brush, double numberSize = 11) =>
        TextLine(NumberText(text, size, weight, brush, numberSize), (size, Face.Text), (numberSize, Face.Mono));

    private static Grid Label(string text, Brush? brush = null) => NumberLine(text, 13, Wt.Medium, brush ?? Theme.Text, 13);

    private static Grid Caption(string text, Brush? brush = null) => TextLine(Theme.T(text, 11, Face.Text, Wt.Regular, brush ?? Theme.Secondary), (11, Face.Text));

    /// <summary>A line that may wrap (errors, the Cursor waiting text).</summary>
    private static TextBlock Wrapping(string text, double size, Brush brush, double lineSpacing = 0)
    {
        var tb = Theme.T(text, size, Face.Text, Wt.Regular, brush);
        tb.TextWrapping = TextWrapping.Wrap;
        tb.VerticalAlignment = VerticalAlignment.Center;
        if (lineSpacing > 0)
        {
            tb.LineHeight = Theme.LineHeight(size, Face.Text) + lineSpacing;
            tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }
        return tb;
    }

    // -- surfaces -------------------------------------------------------------------------------------

    /// <summary>The panel's card (gradient, top highlight, tight shadow); 16 DIP sides, 6 top and bottom by default.</summary>
    private static Grid Card(UIElement content, double top = 6, double bottom = 6) =>
        Theme.Card(content, new Thickness(15, top - 1, 15, bottom - 1));

    /// <summary>Rows inside a card: each 36 DIP (48 tall) under a 1 DIP slot the rule between rows is drawn in.</summary>
    private static StackPanel Rows() => new();

    /// <summary>One card row: <paramref name="left"/> at the start, the controls at the end (Mac <c>SettingsRow</c>).</summary>
    private static Grid Row(bool first, UIElement left, UIElement[] right, bool tall = false, double spacing = 10)
    {
        var slot = new Grid { MinHeight = (tall ? 48 : 36) + 1 };
        if (!first) slot.Children.Add(Theme.RuleLine());
        var line = new Grid { Margin = new Thickness(0, 1, 0, 0), ColumnSpacing = spacing };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (left is FrameworkElement fl) fl.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(left);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var r in right) controls.Children.Add(r);
        Grid.SetColumn(controls, 1);
        line.Children.Add(controls);
        slot.Children.Add(line);
        return slot;
    }

    /// <summary>A row's label with an optional caption line under it (Mac <c>SettingsRowLabel</c>).</summary>
    private static FrameworkElement RowLabel(string title, string? caption = null, Brush? captionBrush = null)
    {
        if (caption == null) return Label(title);
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Label(title));
        var c = Wrapping(caption, 11, captionBrush ?? Theme.Secondary);
        // A caption is a result or an error that just appeared: Narrator says it.
        AutomationProperties.SetLiveSetting(c, AutomationLiveSetting.Polite);
        stack.Children.Add(c);
        return stack;
    }

    /// <summary>
    /// The page's title line (Mac <c>SettingsPageHeader</c>, modern): 44 DIP, the
    /// title at 28 from the column's edge; a detail on the title's baseline and a
    /// button at the end, centred on the line.
    /// </summary>
    private static Grid PageHeader(string title, string? detail = null, UIElement? trailing = null, bool advanced = false)
    {
        var g = new Grid { Height = 44, Padding = new Thickness(16, 12, 16, 12) };
        var tb = Theme.Block(Theme.R(title, 13, Face.Text, Wt.SemiBold, Theme.Text, -0.13));
        if (detail != null)
        {
            tb.Inlines.Add(Theme.Gap(10));
            foreach (var (part, number) in SettingsRules.Runs(detail))
                tb.Inlines.Add(Theme.R(part, 11, number ? Face.Mono : Face.Text, Wt.Regular, Theme.Secondary));
        }
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(TextLine(tb, (13, Face.Text), (11, Face.Mono)));
        if (advanced) left.Children.Add(Tag("高级"));
        g.Children.Add(left);
        if (trailing is FrameworkElement t)
        {
            t.HorizontalAlignment = HorizontalAlignment.Right;
            t.VerticalAlignment = VerticalAlignment.Center;
            // A 24 DIP button overhangs the 20 DIP line evenly (and is not clipped to it).
            t.Margin = new Thickness(0, -2, 0, -2);
            g.Children.Add(t);
        }
        AutomationProperties.SetHeadingLevel(tb, AutomationHeadingLevel.Level1);
        return g;
    }

    /// <summary>
    /// A group title above its card (Mac <c>SettingsSectionTitle</c>, modern —
    /// System Settings' grouped header): 13 semibold in the text colour on the
    /// cards' text line, 16 over its 20 DIP line and 4 under it.
    /// </summary>
    private static Grid SectionTitle(string title, double top = 16)
    {
        var g = new Grid { Height = top + 20 + 4, Padding = new Thickness(16, top, 16, 4) };
        var tb = Theme.T(title, 13, Face.Text, Wt.SemiBold, Theme.Text);
        AutomationProperties.SetHeadingLevel(tb, AutomationHeadingLevel.Level2);
        g.Children.Add(TextLine(tb, (13, Face.Text)));
        return g;
    }

    /// <summary>The 18 DIP uncoloured pill after a title (「高级」, 「测试版」).</summary>
    private static Border Tag(string text)
    {
        var tb = Theme.T(text, 11, Face.Text, Wt.Medium, Theme.Secondary);
        return new Border
        {
            Height = 18,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(9),
            Background = Inset,
            Child = TextLine(tb, (11, Face.Text)),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    // -- status ----------------------------------------------------------------------------------------

    /// <summary>6 DIP dot: lit (86 % ink) ok, amber, red, or a hollow ring for "nothing found" (Mac <c>SettingsStatusDot</c>, modern).</summary>
    private static FrameworkElement StatusDot(StatusKind kind, bool dimmed = false)
    {
        var e = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        switch (kind)
        {
            case StatusKind.Ok:
                e.Fill = Theme.Strong;
                e.Opacity = dimmed ? 0.45 : 1;
                break;
            case StatusKind.Warning:
                e.Fill = Theme.AmberBrush;
                e.Opacity = dimmed ? 0.45 : 1;
                break;
            case StatusKind.Error:
                e.Fill = Theme.RedBrush;
                break;
            default:
                e.Stroke = Theme.Solid(Theme.TextC(0.38));
                e.StrokeThickness = 1.5;
                break;
        }
        return e;
    }

    /// <summary>SF "checkmark" at 11 pt bold, in the lit colour.</summary>
    private static FrameworkElement CheckMark(double size = 11)
    {
        double w = size * 1.05, h = size * 0.82;
        var c = new Canvas { Width = w, Height = h, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        c.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, w * 0.08, h * 0.55, w * 0.38, h * 0.88, w * 0.92, h * 0.1)), Theme.Strong, size * 0.16));
        return c;
    }

    // -- buttons ---------------------------------------------------------------------------------------

    /// <summary>A chrome-less button around drawn content: focus, Enter/Space, Narrator as a normal Windows button.</summary>
    private Button Bare(UIElement content, string key, string name, Action click, Action<bool>? hover = null, string? tooltip = null)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.Resources["BareButtonStyle"],
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(b, name);
        if (tooltip != null) ToolTipService.SetToolTip(b, new ToolTip { Content = tooltip });
        b.Click += (_, _) =>
        {
            focusKey = key;
            focusByKeyboard = b.FocusState == FocusState.Keyboard;
            ShellLog.Write($"settings click {key}");
            click();
        };
        if (hover != null)
        {
            b.PointerEntered += (_, _) => hover(true);
            b.PointerExited += (_, _) => hover(false);
            b.PointerCanceled += (_, _) => hover(false);
        }
        Focusable(b, key);
        return b;
    }

    private enum PillKind { Normal, Primary }

    /// <summary>
    /// The panel's 24 DIP pill (Mac <c>SettingsButtonStyle</c>, modern): 10 % ink,
    /// fully round, 13 medium; 「链接」 while unlinked is the one white button.
    /// Windows adds a slightly brighter fill under the pointer.
    /// </summary>
    private Button Pill(string title, string key, Action click, bool enabled = true, PillKind kind = PillKind.Normal,
        UIElement? icon = null, string? name = null, string? tooltip = null)
    {
        bool primary = kind == PillKind.Primary;
        var rest = primary ? Theme.Text : Theme.Chip;
        var label = Theme.T(title, 13, Face.Text, primary ? Wt.SemiBold : Wt.Medium, primary ? Theme.Solid(Theme.Hex(0x16191C)) : Theme.Text);
        var inside = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (icon != null) inside.Children.Add(icon);
        inside.Children.Add(TextLine(label, (13, Face.Text)));
        var pill = new Border
        {
            Height = 24,
            Padding = new Thickness(11, 0, 11, 0),
            CornerRadius = new CornerRadius(12),
            Background = rest,
            Child = inside,
        };
        var b = Bare(pill, key, name ?? title, click, on =>
        {
            if (!primary) pill.Background = on ? Theme.Solid(Theme.TextC(0.15)) : rest;
        }, tooltip);
        b.IsEnabled = enabled;
        b.Opacity = enabled ? 1 : 0.4;
        b.IsEnabledChanged += (_, _) => b.Opacity = b.IsEnabled ? 1 : 0.4;
        b.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => pill.Opacity = 0.75), true);
        b.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => pill.Opacity = 1), true);
        b.PointerExited += (_, _) => pill.Opacity = 1;
        return b;
    }

    /// <summary>A Segoe Fluent glyph in a pill (SF 10 pt semibold before a title).</summary>
    private static FrameworkElement PillGlyph(string glyph) => Icons.Fluent(glyph, 10, Theme.Text);

    /// <summary>＋ / － on the 数据目录 page: the panel's 22 DIP round button.</summary>
    private Button RoundButton(bool plus, string key, string name, Action click, bool enabled, string tooltip)
    {
        var c = new Canvas { Width = 22, Height = 22, IsHitTestVisible = false };
        c.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, 7, 11, 15, 11)), Theme.Text, 1.4));
        if (plus) c.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, 11, 7, 11, 15)), Theme.Text, 1.4));
        var circle = new Grid { Width = 22, Height = 22 };
        var face = new Ellipse { Width = 22, Height = 22, Fill = Theme.Chip };
        circle.Children.Add(face);
        circle.Children.Add(c);
        var b = Bare(circle, key, name, click, on => face.Fill = on ? Theme.Solid(Theme.TextC(0.15)) : Theme.Chip, tooltip);
        b.IsEnabled = enabled;
        b.Opacity = enabled ? 1 : 0.4;
        return b;
    }

    // -- switch ----------------------------------------------------------------------------------------

    /// <summary>
    /// The 30 × 18 switch (Mac <c>SettingsSwitchTrack</c>, modern): on is a lit
    /// groove and a glowing knob, off a dark groove and a dim knob. A toggle
    /// button underneath, so Narrator reads its name and on/off.
    /// </summary>
    private ToggleButton Switch(bool on, string name, string key, Action<bool> changed, bool enabled = true)
    {
        var host = new Grid { Width = 30, Height = 18 };
        void Draw(bool value)
        {
            host.Children.Clear();
            foreach (var part in SwitchTrack(value)) host.Children.Add(part);
        }
        Draw(on);
        var b = new ToggleButton
        {
            Style = (Style)Application.Current.Resources["BareToggleButtonStyle"],
            Content = host,
            IsChecked = on,
            IsEnabled = enabled,
            Opacity = enabled ? 1 : 0.4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(b, name);
        // Checked / Unchecked rather than Click: Narrator and other assistive tools toggle without a click.
        void Toggled(bool value)
        {
            focusKey = key;
            focusByKeyboard = b.FocusState == FocusState.Keyboard;
            Draw(value);
            ShellLog.Write($"settings switch {key} {(value ? "on" : "off")}");
            changed(value);
        }
        b.Checked += (_, _) => Toggled(true);
        b.Unchecked += (_, _) => Toggled(false);
        Focusable(b, key);
        return b;
    }

    private static IEnumerable<UIElement> SwitchTrack(bool on)
    {
        // The groove: a 1 DIP light lip under it, a dark inner shadow along its top.
        yield return new Border { CornerRadius = new CornerRadius(9), Background = Theme.Solid(Theme.Hex(0xFFFFFF, 0.06)), Margin = new Thickness(0, 1, 0, -1) };
        yield return new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = on ? Theme.VerticalGradient(Theme.Hex(0x59616A), Theme.Hex(0x767F88)) : Theme.Solid(Theme.Well),
            BorderThickness = new Thickness(1),
            BorderBrush = Theme.AbsoluteVerticalGradient(Theme.Hex(0x000000, on ? 0.5 : 0.8), Theme.Hex(0x000000, 0), 0, 7),
        };
        var knob = new Grid { Width = 14, Height = 14, Margin = new Thickness(2), HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        if (on)
        {
            var glow = new RadialGradientBrush();
            glow.GradientStops.Add(new GradientStop { Color = Theme.TextC(0.40), Offset = 0.55 });
            glow.GradientStops.Add(new GradientStop { Color = Theme.TextC(0), Offset = 1 });
            knob.Children.Add(new Ellipse { Width = 20, Height = 20, Fill = glow, Margin = new Thickness(-3) });
        }
        knob.Children.Add(new Ellipse { Width = 14, Height = 14, Fill = Theme.Solid(Theme.Hex(0x000000, on ? 0.45 : 0.6)), RenderTransform = new TranslateTransform { Y = 1 } });
        knob.Children.Add(new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = on ? Theme.Solid(Theme.LampOn) : Theme.VerticalGradient(Theme.Hex(0x3B4148), Theme.Hex(0x2A2F35)),
            Stroke = on ? null : Theme.AbsoluteVerticalGradient(Theme.Hex(0xFFFFFF, 0.12), Theme.Hex(0xFFFFFF, 0), 0, 7),
            StrokeThickness = 1,
        });
        yield return knob;
    }

    // -- segments ---------------------------------------------------------------------------------------

    /// <summary>A two-way choice as the panel's period chips: 20 DIP pills, the chosen one lit (Mac <c>SettingsSegmented</c>, modern). A radio group for Narrator.</summary>
    private FrameworkElement Segmented<T>(string group, IReadOnlyList<(T Value, string Title)> options, T selected, Action<T> choose, bool enabled = true)
        where T : notnull
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Opacity = enabled ? 1 : 0.6 };
        foreach (var (value, title) in options)
        {
            bool on = EqualityComparer<T>.Default.Equals(value, selected);
            var text = Theme.T(title, 11, Face.Text, on ? Wt.Medium : Wt.Regular, on ? Theme.Text : Theme.Secondary);
            var chip = new Border
            {
                Height = 20,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(10),
                Background = on ? Theme.Chip : Theme.Transparent,
                Child = TextLine(text, (11, Face.Text)),
            };
            var b = new RadioButton
            {
                Style = (Style)Application.Current.Resources["BareRadioButtonStyle"],
                Content = chip,
                GroupName = group,
                IsChecked = on,
                IsEnabled = enabled,
            };
            AutomationProperties.SetName(b, title);
            var v = value;
            string key = group + "-" + title;
            b.Checked += (_, _) =>
            {
                if (EqualityComparer<T>.Default.Equals(v, selected)) return;
                focusKey = key;
                focusByKeyboard = b.FocusState == FocusState.Keyboard;
                choose(v);
            };
            if (!on)
            {
                b.PointerEntered += (_, _) => text.Foreground = Theme.Text;
                b.PointerExited += (_, _) => text.Foreground = Theme.Secondary;
            }
            Focusable(b, key);
            row.Children.Add(b);
        }
        return row;
    }

    // -- fields -----------------------------------------------------------------------------------------

    /// <summary>
    /// The panel's date field as a password box (Mac <c>SettingsTextField</c>,
    /// modern, secure): 24 DIP, 8 % ink, radius 6, 11 DIP number face, the
    /// prompt in the text face while empty, a lit ring while editing. What is
    /// typed lives in the model, so a rebuild keeps it and the keyboard.
    /// </summary>
    private FrameworkElement SecureField(string prompt, string text, string key, string help, Action<string> changed, Action submit, Action? escape, bool enabled)
    {
        var (family, weight) = Theme.Font(Face.Mono, Wt.Regular);
        var box = new PasswordBox
        {
            Password = text,
            PasswordRevealMode = PasswordRevealMode.Hidden,
            FontFamily = family,
            FontWeight = weight,
            FontSize = 11,
            Foreground = Theme.Text,
            Background = Theme.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4, 8, 0),
            MinHeight = 0,
            MinWidth = 0,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            IsTextScaleFactorEnabled = false,
            IsEnabled = enabled,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        foreach (var state in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled" })
            box.Resources[state] = Theme.Transparent;
        foreach (var state in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled" })
            box.Resources[state] = Theme.Transparent;
        foreach (var state in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused", "TextControlForegroundDisabled" })
            box.Resources[state] = Theme.Text;
        AutomationProperties.SetName(box, prompt);
        AutomationProperties.SetHelpText(box, help);
        ToolTipService.SetToolTip(box, help);

        var placeholder = Theme.T(prompt, 11, Face.Text, Wt.Regular, Theme.Tertiary);
        var promptLine = TextLine(placeholder, (11, Face.Text));
        promptLine.Margin = new Thickness(8, 0, 8, 0);
        promptLine.IsHitTestVisible = false;
        promptLine.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var ring = new Border { CornerRadius = new CornerRadius(7.5), BorderThickness = new Thickness(1.5), BorderBrush = Theme.Transparent, Margin = new Thickness(-1.5), IsHitTestVisible = false };
        var field = new Grid { Height = 24 };
        field.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = Inset, IsHitTestVisible = false });
        field.Children.Add(promptLine);
        field.Children.Add(box);
        field.Children.Add(ring);

        box.PasswordChanged += (_, _) =>
        {
            promptLine.Visibility = box.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            changed(box.Password);
        };
        box.GotFocus += (_, _) => ring.BorderBrush = StrongLine;
        box.LostFocus += (_, _) => ring.BorderBrush = Theme.Transparent;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { submit(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape && escape != null) { escape(); e.Handled = true; }
        };
        Focusable(box, key);
        return field;
    }

    // -- small marks ------------------------------------------------------------------------------------

    /// <summary>The row-start chevron: right when closed, down when open (Mac <c>DisclosureTriangle</c>).</summary>
    private static FrameworkElement Disclosure(bool open)
    {
        var c = new Canvas { Width = 12, Height = 12, IsHitTestVisible = false };
        c.Children.Add(Geo.Stroke(Geo.Geometry(Geo.Poly(false, 4.3, 2.3, 8, 6, 4.3, 9.7)), Theme.Secondary, 1.9));
        if (open)
        {
            c.RenderTransformOrigin = new Point(0.5, 0.5);
            c.RenderTransform = new RotateTransform { Angle = 90 };
        }
        return c;
    }

    /// <summary>Six dots, always visible: the row can be dragged (Mac <c>DragHandle</c>).</summary>
    private static FrameworkElement DragHandle(bool dimmed)
    {
        var c = new Canvas { Width = 10, Height = 16, Opacity = dimmed ? 0.4 : 0.8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var x in new[] { 2.6, 7.4 })
        {
            foreach (var y in new[] { 3.0, 8.0, 13.0 })
            {
                var dot = new Ellipse { Width = 2.4, Height = 2.4, Fill = Theme.Tertiary };
                Canvas.SetLeft(dot, x - 1.2);
                Canvas.SetTop(dot, y - 1.2);
                c.Children.Add(dot);
            }
        }
        ToolTipService.SetToolTip(c, "拖动排序");
        AutomationProperties.SetAccessibilityView(c, AccessibilityView.Raw);
        return c;
    }

    /// <summary>A provider's mark in its 22 DIP slot, 15 DIP, at the start of the slot.</summary>
    private static FrameworkElement Mark(Backend.Provider provider, Brush brush)
    {
        var mark = Icons.Mark(State.DisplayMapping.Provider(provider), 15, brush);
        var slot = new Grid { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        mark.VerticalAlignment = VerticalAlignment.Center;
        slot.Children.Add(mark);
        return slot;
    }
}
