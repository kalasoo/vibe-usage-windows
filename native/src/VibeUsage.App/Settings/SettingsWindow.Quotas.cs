using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Panel;
using VibeUsage.App.Shell;
using VibeUsage.Backend;
using Windows.Foundation;
using D = VibeUsage.Display;

namespace VibeUsage.App.Settings;

/// <summary>
/// 订阅配额 (Mac <c>SettingsQuotaPage</c>, modern): one table of every product
/// — mark and name, local status, the panel-card switch, a drag handle — the
/// enabled ones first, the rest under 「未开启」; the order and switches are
/// the panel's own. ZCode (its key) and Cursor (its sign-in) open into the
/// row's second line. Under the table, 「隐私保护」 with 「没检测到代理时」.
/// No explanatory sentences on the page (maintainer 2026-11-26).
/// </summary>
internal sealed partial class SettingsWindow
{
    private const double StatusWidth = 96, NameInset = 36;
    private readonly List<(Provider Provider, FrameworkElement Row)> rowsForDrag = [];
    private RowDrag? drag;
    private bool renderAfterDrag;
    private int shownFlash;
    private int revealedRequest;
    private DateTimeOffset flashStarted;
    private Flyout? egressMenu;

    /// <summary>CI: open the egress menu once the page has its data (the menu scene).</summary>
    public bool OpenMenuOnLoad { get; set; }

    private Button? egressButton;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? menuTimer;

    /// <summary>Opens the menu on the current button a moment after the page settled (its reads redraw the page). The timer is kept in a field: an unreferenced one can be collected before it fires.</summary>
    private void OpenMenuWhenSettled()
    {
        menuTimer = DispatcherQueue.CreateTimer();
        menuTimer.Interval = TimeSpan.FromMilliseconds(1200);
        menuTimer.IsRepeating = false;
        menuTimer.Tick += (_, _) =>
        {
            menuTimer = null;
            bool ready = egressMenu != null && egressButton?.XamlRoot != null;
            ShellLog.Write($"settings egress menu scene open ready={ready}");
            if (ready) egressMenu!.ShowAt(egressButton!);
        };
        menuTimer.Start();
    }

    private sealed class RowDrag
    {
        public Provider Provider;
        public Point Start;
        public bool Active;
        public FrameworkElement? Row;
        public (Provider Row, bool After)? Over;
    }

    private void QuotasPage()
    {
        var products = model.Products ?? [];
        var order = model.TabOrder;
        var enabled = order.Where(model.IsSelected).ToArray();
        var disabled = order.Where(p => !model.IsSelected(p)).ToArray();
        var rediscover = Pill("重新检测", "rediscover", model.Rediscover, icon: QuotaIcons.Refresh(Theme.Text), tooltip: "重新检测本机产品");
        page.Children.Add(PageHeader("订阅配额", $"{enabled.Length} / {products.Length} 已开启 · 拖动排序", rediscover));

        var table = new StackPanel();
        table.Children.Add(TableHeader());
        for (int i = 0; i < enabled.Length; i++) table.Children.Add(ProductRow(products, enabled[i], i > 0, enabled, disabled));
        if (disabled.Length > 0)
        {
            var off = new Grid { MinHeight = 26 };
            off.Children.Add(Theme.RuleLine());
            off.Children.Add(Caption("未开启"));
            table.Children.Add(off);
            for (int i = 0; i < disabled.Length; i++) table.Children.Add(ProductRow(products, disabled[i], i > 0, enabled, disabled));
        }
        page.Children.Add(Card(table, top: 2));
        if (model.QuotaError is { } error)
        {
            var tb = Wrapping(error, 11, Theme.RedBrush);
            tb.Margin = new Thickness(16, 8, 16, 0);
            page.Children.Add(tb);
        }

        page.Children.Add(SectionTitle("隐私保护"));
        var privacy = Rows();
        privacy.Children.Add(Row(true, Label("没检测到代理时"), [EgressPicker()]));
        page.Children.Add(Card(privacy));
    }

    /// <summary>工具 · 状态 · 面板卡片, on the row columns.</summary>
    private static FrameworkElement TableHeader()
    {
        var g = new Grid { Height = 28, Padding = new Thickness(NameInset, 0, 0, 0), ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StatusWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        g.Children.Add(Caption("工具"));
        var status = Caption("状态");
        Grid.SetColumn(status, 1);
        g.Children.Add(status);
        var card = Caption("面板卡片");
        card.HorizontalAlignment = HorizontalAlignment.Right;
        // Wider than its 30 DIP column, as on the Mac: it reaches left over the gap.
        card.Margin = new Thickness(-40, 0, 0, 0);
        Grid.SetColumn(card, 2);
        g.Children.Add(card);
        var rule = Theme.RuleLine();
        rule.VerticalAlignment = VerticalAlignment.Bottom;
        rule.Margin = new Thickness(-NameInset, 0, 0, 0);
        Grid.SetColumnSpan(rule, 4);
        g.Children.Add(rule);
        return g;
    }

    private FrameworkElement ProductRow(QuotaProduct[] products, Provider provider, bool separated, Provider[] enabled, Provider[] disabled)
    {
        var product = products.FirstOrDefault(p => p.Provider == provider) ?? new QuotaProduct(provider, provider.ToString(), "ready", false);
        string name = D.ProviderNames.DisplayName(State.DisplayMapping.Provider(provider));
        bool on = model.IsSelected(provider);
        bool configurable = model.Configurable(provider);
        bool expanded = configurable && model.Expanded.Contains(provider);
        var status = model.ProductStatus(product);

        var block = new StackPanel();
        var slot = new Grid { Height = 37 };
        if (separated) slot.Children.Add(Theme.RuleLine());

        // The flash after arriving from the panel: the panel's row wash, reaching 8 DIP into the card's padding.
        if (model.Flash == provider && model.FlashRequest > 0)
        {
            var wash = new Border { CornerRadius = new CornerRadius(6), Background = Theme.Chip, Margin = new Thickness(-8, 1, -8, 0), IsHitTestVisible = false };
            slot.Children.Add(wash);
            Pulse(wash);
            int request = model.FlashRequest;
            block.Loaded += (_, _) =>
            {
                if (revealedRequest == request || model.FlashRequest != request || model.Flash != provider) return;
                revealedRequest = request;
                block.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 });
            };
        }

        var line = new Grid { Margin = new Thickness(14, 1, 0, 0), ColumnSpacing = 10, Background = Theme.Transparent };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StatusWidth) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });

        var nameArea = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameArea.Children.Add(Mark(provider, Theme.Solid(Theme.TextC(on ? 0.86 : 0.45))));
        var nameText = Theme.T(name, 13, Face.Text, Wt.Medium, on ? Theme.Text : Theme.Secondary);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameArea.Children.Add(TextLine(nameText, (13, Face.Text)));
        line.Children.Add(nameArea);

        var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        cell.Children.Add(StatusDot(status.Kind, dimmed: !on));
        var statusBrush = status.Kind switch { StatusKind.Warning => Theme.AmberBrush, StatusKind.Error => Theme.RedBrush, _ => Theme.Secondary };
        cell.Children.Add(TextLine(Theme.T(status.Text, 11, Face.Text, Wt.Regular, statusBrush), (11, Face.Text)));
        Grid.SetColumn(cell, 1);
        line.Children.Add(cell);

        var toggle = Switch(on, name + " 面板卡片", "card-" + provider, value => model.SetSelected(provider, value));
        AutomationProperties.SetHelpText(toggle, status.Text + "；Alt+上下方向键调整顺序");
        toggle.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (!e.KeyStatus.IsMenuKeyDown || e.Key is not (Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)) return;
            e.Handled = true;
            var group = on ? enabled : disabled;
            int i = Array.IndexOf(group, provider);
            int j = e.Key == Windows.System.VirtualKey.Up ? i - 1 : i + 1;
            if (j < 0 || j >= group.Length) return;
            var (ok, before) = SettingsRules.DropTarget(provider, group[j], dropAfter: j > i, enabled, disabled);
            if (ok) model.Move(provider, before);
        }), true);
        Grid.SetColumn(toggle, 2);
        line.Children.Add(toggle);

        var handle = DragHandle(dimmed: !on);
        Grid.SetColumn(handle, 3);
        line.Children.Add(handle);
        slot.Children.Add(line);

        if (configurable)
        {
            var disclosure = Bare(Sized(Disclosure(expanded), 20), "disclose-" + provider, (expanded ? "收起 " : "展开 ") + name,
                () => model.ToggleExpanded(provider), tooltip: expanded ? "收起" : "展开");
            disclosure.Margin = new Thickness(-4, 1, 0, 0);
            disclosure.HorizontalAlignment = HorizontalAlignment.Left;
            slot.Children.Add(disclosure);
        }
        AttachDrag(line, provider, configurable, enabled, disabled);
        rowsForDrag.Add((provider, slot));
        block.Children.Add(slot);

        if (expanded)
        {
            var body = provider == Provider.Cursor ? CursorBlock() : ZCodeBlock();
            body.Margin = new Thickness(NameInset, 0, 0, 10);
            block.Children.Add(body);
        }
        return block;
    }

    private static Grid Sized(UIElement child, double size)
    {
        var g = new Grid { Width = size, Height = size, Background = Theme.Transparent };
        if (child is FrameworkElement fe)
        {
            fe.HorizontalAlignment = HorizontalAlignment.Center;
            fe.VerticalAlignment = VerticalAlignment.Center;
        }
        g.Children.Add(child);
        return g;
    }

    /// <summary>The flash fades from full to nothing over 1.2 s after a 0.25 s pause; a rebuild mid-way carries on where it was.</summary>
    private void Pulse(Border wash)
    {
        if (shownFlash != model.FlashRequest)
        {
            shownFlash = model.FlashRequest;
            flashStarted = DateTimeOffset.Now;
        }
        double elapsed = (DateTimeOffset.Now - flashStarted).TotalSeconds;
        const double delay = 0.25, fade = 1.2;
        if (elapsed >= delay + fade)
        {
            wash.Opacity = 0;
            return;
        }
        wash.Loaded += (_, _) =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(wash);
            var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            double left = Math.Max(0, delay - elapsed);
            double startAt = Math.Max(0, elapsed - delay) / fade;
            animation.InsertKeyFrame(0f, (float)(1 - startAt));
            animation.InsertKeyFrame(1f, 0f, visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0, 0), new Vector2(0.58f, 1)));
            animation.DelayTime = TimeSpan.FromSeconds(left);
            animation.Duration = TimeSpan.FromSeconds(fade * (1 - startAt) + 0.001);
            animation.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
            visual.StartAnimation("Opacity", animation);
        };
    }

    // -- drag to reorder -------------------------------------------------------------------------

    /// <summary>
    /// Pressing a row and moving it reorders it inside its own group (Mac
    /// <c>QuotaReorder</c>): a lifted copy follows the pointer, a line shows
    /// where it goes. A press without a move on ZCode or Cursor opens its row.
    /// The switch and the chevron are buttons and keep their own presses.
    /// </summary>
    private void AttachDrag(FrameworkElement row, Provider provider, bool configurable, Provider[] enabled, Provider[] disabled)
    {
        row.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(root);
            if (!point.Properties.IsLeftButtonPressed) return;
            drag = new RowDrag { Provider = provider, Start = point.Position, Row = row };
            row.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        row.PointerMoved += (_, e) =>
        {
            if (drag?.Provider != provider) return;
            var p = e.GetCurrentPoint(root).Position;
            if (!drag.Active)
            {
                if (Math.Abs(p.X - drag.Start.X) + Math.Abs(p.Y - drag.Start.Y) < 5) return;
                drag.Active = true;
            }
            drag.Over = null;
            foreach (var (other, element) in rowsForDrag)
            {
                var top = element.TransformToVisual(root).TransformPoint(new Point(0, 0)).Y;
                if (p.Y < top || p.Y >= top + element.ActualHeight) continue;
                bool after = p.Y > top + element.ActualHeight / 2;
                var (ok, _) = SettingsRules.DropTarget(provider, other, after, enabled, disabled);
                if (ok) drag.Over = (other, after);
            }
            DrawDrag(p, provider);
        };
        row.PointerReleased += (_, e) =>
        {
            if (drag?.Provider != provider) return;
            var finished = drag;
            row.ReleasePointerCapture(e.Pointer);
            EndDrag();
            if (!finished.Active)
            {
                if (configurable) model.ToggleExpanded(provider);
                return;
            }
            if (finished.Over is { } over)
            {
                var (ok, before) = SettingsRules.DropTarget(provider, over.Row, over.After, enabled, disabled);
                if (ok) model.Move(provider, before);
            }
            if (renderAfterDrag)
            {
                renderAfterDrag = false;
                Render();
            }
        };
        row.PointerCaptureLost += (_, _) =>
        {
            if (drag?.Provider != provider) return;
            EndDrag();
            if (renderAfterDrag)
            {
                renderAfterDrag = false;
                Render();
            }
        };
    }

    private void EndDrag()
    {
        drag = null;
        overlay.Children.Clear();
    }

    /// <summary>The lifted row (Mac <c>QuotaDragPreview</c>, modern) under the pointer, and the drop line.</summary>
    private void DrawDrag(Point pointer, Provider provider)
    {
        overlay.Children.Clear();
        if (drag?.Over is { } over && rowsForDrag.FirstOrDefault(r => r.Provider == over.Row).Row is { } target)
        {
            var origin = target.TransformToVisual(root).TransformPoint(new Point(0, 0));
            var lineBar = new Rectangle { Height = 2, Width = target.ActualWidth + 12, RadiusX = 1, RadiusY = 1, Fill = Theme.Solid(Theme.LampOn) };
            Canvas.SetLeft(lineBar, origin.X - 6);
            Canvas.SetTop(lineBar, origin.Y + (over.After ? target.ActualHeight : 0) - 1);
            overlay.Children.Add(lineBar);
        }
        string name = D.ProviderNames.DisplayName(State.DisplayMapping.Provider(provider));
        var inside = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        inside.Children.Add(Mark(provider, Theme.Strong));
        inside.Children.Add(Label(name));
        var preview = new Border
        {
            Width = 420,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = Theme.VerticalGradient(Theme.BlockTop, Theme.BlockBottom),
            BorderThickness = new Thickness(1),
            BorderBrush = Theme.Solid(Theme.Hex(0x000000, 0.45)),
            Padding = new Thickness(16, 0, 14, 0),
            Child = inside,
            Opacity = 0.96,
        };
        Canvas.SetLeft(preview, pointer.X - 60);
        Canvas.SetTop(preview, pointer.Y - 18);
        overlay.Children.Add(preview);
    }

    // -- ZCode ---------------------------------------------------------------------------------------

    /// <summary>
    /// ZCode's key on one line (maintainer 2026-11-20: 「ZCode不要弄两行了」):
    /// region chips, the key field (or 「✓ Key 已保存」), then the buttons.
    /// Saving never turns the switch on; removing turns it off.
    /// </summary>
    private FrameworkElement ZCodeBlock()
    {
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var regions = SettingsRules.ZCodeRegions.Select(r => (r.Region, r.Title)).ToArray();
        grid.Children.Add(Segmented("zcode-region", regions, model.Region, model.SetRegion, enabled: !model.ZCodeBusy));
        if (model.ShowsSavedZCodeKey)
        {
            var saved = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            saved.Children.Add(CheckMark());
            saved.Children.Add(TextLine(Theme.T("Key 已保存", 13, Face.Text, Wt.Regular, Theme.Text), (13, Face.Text)));
            Grid.SetColumn(saved, 1);
            grid.Children.Add(saved);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(Pill("更换", "zcode-replace", () =>
            {
                model.BeginReplacingZCodeKey();
                focusKey = "zcode-key";
                focusByKeyboard = true;
            }, enabled: !model.ZCodeBusy));
            buttons.Children.Add(Pill("移除", "zcode-remove", model.RemoveZCodeKey, enabled: !model.ZCodeBusy, name: "移除 ZCode Key"));
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
        }
        else
        {
            var keyName = SettingsRules.ZCodeRegions.First(r => r.Region == model.Region).KeyName;
            Button? save = null;
            var field = SecureField("粘贴 API Key", model.ZCodeDraft, "zcode-key", keyName, value =>
            {
                model.ZCodeDraft = value;
                if (save != null)
                {
                    save.IsEnabled = model.CanSaveZCodeKey;
                }
            }, model.SaveZCodeKey, model.ZCodeReplacing ? model.CancelReplacingZCodeKey : null, enabled: !model.ZCodeBusy);
            field.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(field, 1);
            grid.Children.Add(field);
            save = Pill("保存", "zcode-save", model.SaveZCodeKey, enabled: model.CanSaveZCodeKey, name: "保存 " + keyName);
            Grid.SetColumn(save, 2);
            grid.Children.Add(save);
        }
        if (model.ZCodeError is { } error)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var tb = Wrapping(error, 11, Theme.RedBrush);
            Grid.SetRow(tb, 1);
            Grid.SetColumnSpan(tb, 3);
            grid.Children.Add(tb);
        }
        return grid;
    }

    // -- Cursor --------------------------------------------------------------------------------------

    /// <summary>
    /// Cursor's own sign-in for Vibe Usage on one line: where it stands, then
    /// its buttons (未登录 → 登录; waiting → 取消; signed in → 退出; ended →
    /// 退出 / 重新登录). Words are the Mac's, character for character.
    /// </summary>
    private FrameworkElement CursorBlock()
    {
        var login = model.Cursor ?? new CursorLogin("signedOut", null);
        var row = SettingsRules.Cursor(login);
        var stack = new StackPanel { Spacing = 6 };
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement state;
        switch (row.Phase)
        {
            case CursorPhase.Waiting:
            {
                var waiting = new Grid { ColumnSpacing = 8 };
                waiting.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                waiting.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var spin = Icons.Spinner(12);
                spin.VerticalAlignment = VerticalAlignment.Top;
                spin.Margin = new Thickness(0, 3, 0, 0);
                waiting.Children.Add(spin);
                var text = Wrapping(row.Text ?? "", 13, Theme.Text, lineSpacing: 2);
                AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
                Grid.SetColumn(text, 1);
                waiting.Children.Add(text);
                state = waiting;
                break;
            }
            case CursorPhase.SignedIn:
            {
                var signedIn = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                signedIn.Children.Add(CheckMark());
                var email = Theme.T(row.Text ?? "", 13, Face.Text, Wt.Regular, Theme.Text);
                email.TextTrimming = TextTrimming.CharacterEllipsis;
                email.MaxWidth = 300;
                ToolTipService.SetToolTip(email, row.Text);
                signedIn.Children.Add(TextLine(email, (13, Face.Text)));
                state = signedIn;
                break;
            }
            case CursorPhase.Expired:
                state = TextLine(Theme.T(row.Text ?? "", 13, Face.Text, Wt.Regular, Theme.AmberBrush), (13, Face.Text));
                break;
            default:
                state = row.Text != null ? TextLine(Theme.T(row.Text, 13, Face.Text, Wt.Regular, Theme.Secondary), (13, Face.Text)) : new Grid();
                break;
        }
        line.Children.Add(state);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var action in row.Actions)
        {
            var a = action;
            buttons.Children.Add(Pill(a.Label, "cursor-" + a.Kind, () => CursorAct(a.Kind, row.Phase), name: a.Label + " Cursor"));
        }
        Grid.SetColumn(buttons, 1);
        line.Children.Add(buttons);
        stack.Children.Add(line);
        string? error = row.Phase != CursorPhase.Waiting ? model.CursorError ?? row.Error : null;
        if (error != null) stack.Children.Add(Wrapping(error, 11, Theme.RedBrush));
        return stack;
    }

    /// <summary>Signing out of a kept sign-in asks first (one sentence); an ended one has nothing left to revoke and goes at once.</summary>
    private async void CursorAct(CursorActionKind kind, CursorPhase phase)
    {
        if (kind == CursorActionKind.Logout && phase == CursorPhase.SignedIn)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                RequestedTheme = ElementTheme.Dark,
                Title = SettingsRules.CursorLogoutTitle,
                Content = SettingsRules.CursorLogoutMessage,
                PrimaryButtonText = "退出",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            catch (Exception ex)
            {
                ShellLog.Write($"settings: cursor dialog {ex.GetType().Name}");
                return;
            }
        }
        model.CursorAct(kind);
    }

    // -- 没检测到代理时 -----------------------------------------------------------------------------------

    /// <summary>The panel's menu as a button with the current choice and a small chevron (Mac <c>SettingsMenuPicker</c>).</summary>
    private Button EgressPicker()
    {
        var mode = model.Settings?.EgressMode ?? EgressMode.Auto;
        var title = SettingsRules.EgressModes.First(m => m.Mode == mode).Title;
        var chevron = Icons.Chevron(false, Theme.Secondary, 8);
        chevron.Margin = new Thickness(2, 1, 0, 0);
        var picker = Pill(title, "egress", () => { }, icon: null, name: "没检测到代理时，" + title);
        if (picker.Content is Border { Child: StackPanel inside }) inside.Children.Add(chevron);
        var options = new List<Button>();
        var list = new StackPanel();
        egressMenu = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            Content = list,
            FlyoutPresenterStyle = MenuPresenterStyle(),
        };
        foreach (var (value, text) in SettingsRules.EgressModes)
        {
            var v = value;
            bool on = v == mode;
            var row = new Grid { Height = 26, Padding = new Thickness(8, 0, 8, 0), Background = Theme.Transparent };
            var wash = new Border { CornerRadius = new CornerRadius(6), Background = Theme.Transparent, Margin = new Thickness(-8, 0, -8, 0) };
            row.Children.Add(wash);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(Icons.Lamp(on));
            content.Children.Add(TextLine(Theme.T(text, 13, Face.Text, on ? Wt.Medium : Wt.Regular, on ? Theme.Text : Theme.Strong), (13, Face.Text)));
            row.Children.Add(content);
            var b = new Button
            {
                Style = (Style)Application.Current.Resources["BareButtonStyle"],
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(b, text);
            AutomationProperties.SetItemStatus(b, on ? "已选择" : "");
            b.PointerEntered += (_, _) => wash.Background = Theme.Chip;
            b.PointerExited += (_, _) => wash.Background = Theme.Transparent;
            // The pointer's wash, or the keyboard's: opening the menu puts the focus on the choice without a wash (Mac).
            b.GotFocus += (_, _) => { if (b.FocusState == FocusState.Keyboard) wash.Background = Theme.Chip; };
            b.LostFocus += (_, _) => wash.Background = Theme.Transparent;
            b.Click += (_, _) =>
            {
                egressMenu?.Hide();
                focusKey = "egress";
                focusByKeyboard = true;
                if (v != mode) model.SetEgressMode(v);
            };
            b.KeyDown += (_, e) =>
            {
                int i = options.IndexOf(b);
                int j = e.Key switch { Windows.System.VirtualKey.Down => i + 1, Windows.System.VirtualKey.Up => i - 1, _ => -2 };
                if (j == -2) return;
                e.Handled = true;
                options[(j + options.Count) % options.Count].Focus(FocusState.Keyboard);
            };
            options.Add(b);
            list.Children.Add(b);
        }
        var menu = egressMenu;
        menu.Opened += (_, _) =>
        {
            ShellLog.Write("settings egress menu opened");
            options[SettingsRules.EgressModes.ToList().FindIndex(m => m.Mode == mode)].Focus(FocusState.Programmatic);
        };
        menu.Closed += (_, _) =>
        {
            ShellLog.Write("settings egress menu closed");
            if (renderAfterMenu)
            {
                renderAfterMenu = false;
                QueueRender();
            }
        };
        picker.Click += (_, _) => menu.ShowAt(picker);
        egressButton = picker;
        if (OpenMenuOnLoad)
        {
            OpenMenuOnLoad = false;
            OpenMenuWhenSettled();
        }
        return picker;
    }

    private bool renderAfterMenu;

    /// <summary>The menu's card (Mac <c>SettingsMenuList</c>): a raised gradient, radius 10, a dark outline; 172 wide, 6 DIP inside.</summary>
    private static Style MenuPresenterStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Theme.VerticalGradient(Theme.BlockTop, Theme.BlockBottom)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Theme.Solid(Theme.Hex(0x000000, 0.45))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(5)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 172.0));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 172.0));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
        style.Setters.Add(new Setter(Control.IsTabStopProperty, false));
        return style;
    }
}
