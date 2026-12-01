using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;
using VibeUsage.Display;

namespace VibeUsage.App.Panel;

/// <summary>
/// What the panel draws from <see cref="State.AppModel"/>. Period, filter and
/// activity changes update the usage cards. The header (Mac <c>ModernHeaderBar</c>), the
/// 概览 row (<c>ModernSubscriptionRow</c>), the scrolling cards, the footer
/// (<c>ModernFooterBar</c>), sizes and type from the Mac theme. The 订阅配额
/// card is <c>QuotaCard.cs</c> (#95); 近期消耗 is <c>RecentUsage.cs</c> with
/// its filter menu in <c>UsageMenu.cs</c>, and 展开详情 is
/// <c>DetailsCards.cs</c> (#96).
///
/// Every control is a real <see cref="Button"/> with a Narrator name, so
/// keyboard focus, Enter/Space and the Windows focus ring work from the start.
/// </summary>
internal sealed partial class PanelWindow
{
    private readonly Dictionary<string, Control> focusables = [];
    private readonly HashSet<string> usageFocusKeys = [];
    private bool buildingFixedControls;
    private string? focusKey;
    private bool focusByKeyboard;
    private bool showFocusVisuals;
    private string? lastSyncKind;

    private void Render(bool usageOnly = false)
    {
        if (drag?.Active == true)
        {
            // Rebuilding would drop the button being dragged; draw once it is dropped.
            renderPending = true;
            return;
        }
        var now = model.Now;
        // Removing the focused control can move focus to the new header.
        // Restore the user's target from before the tree was replaced.
        var previousKey = focusKey;
        bool previousKeyboard = focusByKeyboard;
        if (model.Classic)
        {
            RenderClassic();
            RestoreFocus(previousKey, previousKeyboard);
            return;
        }
        if (drawingClassic)
        {
            drawingClassic = false;
            ResetClassicOverlay();
            CloseMenu(redraw: false);
            editingClassicDates = false;
            cards.Padding = new Thickness(Theme.CardInset, 0, Theme.CardInset, 0);
            cards.Spacing = Theme.CardSpacing;
            root.Background = Theme.Solid(Theme.Panel);
            scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroller.ChangeView(null, 0, null, true);
            usageOnly = false;
        }
        if (usageOnly)
        {
            if (previousKey == null || !usageFocusKeys.Contains(previousKey)) previousKey = null;
            foreach (var key in usageFocusKeys) focusables.Remove(key);
        }
        else focusables.Clear();
        usageFocusKeys.Clear();
        HideUsageFloat();
        remainderRows.Clear();
        filterButton = null;
        if (!usageOnly)
        {
            buildingFixedControls = true;
            var quota = model.QuotaDisplay(now);
            headerHost.Children.Clear();
            headerHost.Children.Add(Header());
            rowHost.Children.Clear();
            // One subscription opens straight on it and none has nothing to choose: no 概览 row (132f, 132g).
            rowHost.Children.Add(quota.Buttons.Count > 1 ? SubscriptionRow(quota) : new Grid { Height = 4 });
            cards.Children.Clear();
            var quotaCard = QuotaCard(quota);
            cards.Children.Add(model.Style.SwitchBack ? Vertical(Theme.CardSpacing, StyleBanner(false), quotaCard) : quotaCard);
            buildingFixedControls = false;
        }
        else
        {
            while (cards.Children.Count > 1) cards.Children.RemoveAt(cards.Children.Count - 1);
        }
        cards.Children.Add(UsageCard(now));
        if (model.IsConfigured && model.Panel.DetailsExpanded)
        {
            detailHost.Children.Clear();
            detailHost.Children.Add(Details(now));
            cards.Children.Add(detailHost);
        }
        else
        {
            if (retainDetails) cards.Children.Add(detailHost);
            else detailHost.Children.Clear();
            if (openRemainder != null)
            {
                openRemainder = null;
                remainderLayer.Children.Clear();
                remainderList = null;
            }
        }
        if (!model.Panel.FilterMenuOpen) menuLayer.Children.Clear();
        // A new period or filter can leave no 「其余 N 个」 on the card whose list is open: close it.
        if (openRemainder is { } open && !remainderRows.ContainsKey(open))
        {
            ShellLog.Write($"remainder {open} closed (no longer in the ranking)");
            openRemainder = null;
            remainderLayer.Children.Clear();
            remainderList = null;
        }
        ApplyPendingSwitch();
        if (!usageOnly)
        {
            buildingFixedControls = true;
            footerHost.Children.Clear();
            footerHost.Children.Add(Footer());
            buildingFixedControls = false;
        }
        RestoreFocus(previousKey, previousKeyboard);
        if (tooltip != null) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PlaceTooltip);
        else HideTooltip();
    }

    /// <summary>
    /// Registers a control that keeps the keyboard across a rebuild (the
    /// 30 s redraw, a backend event): the key names it by what it is (a
    /// product, an allowance), not by its place, so the same control gets
    /// the focus back.
    /// </summary>
    private void Focusable(Control c, string key)
    {
        focusables[key] = c;
        if (!buildingFixedControls) usageFocusKeys.Add(key);
        c.GotFocus += (_, _) =>
        {
            focusKey = key;
            focusByKeyboard = c.FocusState == FocusState.Keyboard;
        };
    }

    // Activation and rebuilding the header can give a button keyboard focus
    // before FocusFirst runs. Keep the opening modality on replacement controls too.
    public void SetFocusVisuals(bool show)
    {
        if (showFocusVisuals == show) return;
        showFocusVisuals = show;
        foreach (var button in focusables.Values.OfType<Button>()) button.UseSystemFocusVisuals = show;
    }

    /// <summary>After a rebuild, the control the user just used or moved to keeps the keyboard, if the panel has it.</summary>
    private void RestoreFocus(string? key, bool keyboard)
    {
        if (key == null || !focusables.TryGetValue(key, out var b)) return;
        if (Win32.GetForegroundWindow() != Hwnd) return;
        var state = showFocusVisuals && keyboard ? FocusState.Keyboard : FocusState.Pointer;
        DispatcherQueue.TryEnqueue(() => b.Focus(state));
    }

    // -- header (136a) ------------------------------------------------------------------------

    private UIElement Header()
    {
        // The links keep their centre at y=22; the × uses the space above and below them.
        var g = new Grid { Height = 40, Padding = new Thickness(Theme.TextInset, 6, Theme.CardInset, 2) };
        double baseline = Theme.BaselineIn(20, (13, Face.Text));
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 20,
            VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Theme.AtBaseline(Theme.T("Vibe Usage", 13, Face.Text, Wt.SemiBold, Theme.Text, -0.13), baseline));
        bool busy = model.UpdatePhase == Settings.UpdatePhase.Installing;
        bool showUpdate = model.Status?.UpdatesAvailable == true && (model.UpdateOffer != null || busy);
        if (showUpdate)
        {
            var (label, toolTip) = model.PanelUpdateButton;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(busy ? Icons.Spinner(10) : Theme.T("↑", 10, weight: Wt.SemiBold));
            content.Children.Add(Theme.T(label, 11, weight: Wt.Medium));
            var chip = new Border { Background = Theme.Chip, Height = 18, CornerRadius = new CornerRadius(9),
                Padding = new Thickness(6, 0, 8, 0), Child = content };
            var update = Bare(chip, "update", label, () => _ = model.InstallUpdateAsync(), tooltip: toolTip);
            update.IsEnabled = !busy && !model.CheckingUpdate;
            title.Children.Add(update);
        }
        g.Children.Add(title);

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right };
        links.Children.Add(WebLink("网页版", "web", "usage", baseline));
        links.Children.Add(WebLink("排行榜", "rank", "rank", baseline));
        var settings = Theme.T("设置", 13, Face.Text, Wt.Regular, Theme.Secondary);
        links.Children.Add(Bare(Sized(Theme.AtBaseline(settings, baseline), 20), "settings", "设置",
            () => SettingsRequested?.Invoke(Settings.SettingsDestination.Default), Lights(Theme.Secondary, b => settings.Foreground = b)));
        var cancel = Icons.Fluent(Icons.Cancel, 12, Theme.Secondary);
        var dismiss = Bare(cancel, "dismiss", "收起面板", DismissFromHeader,
            Lights(Theme.Secondary, b => cancel.Foreground = b), "收起");
        dismiss.Width = dismiss.Height = 32;
        links.Children.Add(dismiss);
        g.Children.Add(links);
        return g;
    }

    private Button WebLink(string title, string key, string path, double baseline)
    {
        var text = Theme.T(title, 13, Face.Text, Wt.Regular, Theme.Secondary);
        var arrowBrush = new SolidColorBrush(Theme.TextC(0.62 * 0.8));
        var arrow = Icons.ArrowUpRight(arrowBrush);
        arrow.VerticalAlignment = VerticalAlignment.Top;
        arrow.Margin = new Thickness(3, 7, 0, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Theme.AtBaseline(text, baseline));
        row.Children.Add(arrow);
        return Bare(Sized(row, 20), key, title, () => model.OpenWeb(path), on =>
        {
            text.Foreground = on ? Theme.Text : Theme.Secondary;
            foreach (var p in arrow.Children.OfType<Path>()) p.Stroke = on ? new SolidColorBrush(Theme.TextC(0.8)) : arrowBrush;
        });
    }

    // -- 概览 row (133) -----------------------------------------------------------------------

    private UIElement SubscriptionRow(QuotaPanelDisplay quota)
    {
        bool overview = quota.Detail == null;
        var g = new Grid { Height = 46, Padding = new Thickness(Theme.TextInset, 0, Theme.TextInset, 12) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Height = 34 };

        var label = Theme.T("概览", 13, Face.Text, overview ? Wt.SemiBold : Wt.Medium, overview ? Theme.Text : Theme.Secondary);
        var overviewContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        overviewContent.Children.Add(Icons.Lamp(overview));
        overviewContent.Children.Add(Theme.AtBaseline(label, Theme.BaselineIn(34, (13, Face.Text))));
        row.Children.Add(Bare(Sized(overviewContent, 34), "overview", "概览", () => model.Select(null)));

        var sep = VRule(16);
        sep.Margin = new Thickness(12, 0, 12, 0);
        row.Children.Add(sep);

        row.Children.Add(RoundButtons(quota));
        g.Children.Add(row);

        var gear = Icons.Fluent(Icons.Gear, 12.5, Theme.Tertiary);
        var gearBox = new Grid { Width = 22, Height = 22, Background = Theme.Transparent };
        gearBox.Children.Add(gear);
        var gearButton = Bare(gearBox, "gear", "打开订阅配额设置", () => SettingsRequested?.Invoke(new Settings.SettingsDestination.Quotas()),
            Lights(Theme.Tertiary, b => gear.Foreground = b), "打开订阅配额设置");
        gearButton.HorizontalAlignment = HorizontalAlignment.Right;
        gearButton.Margin = new Thickness(0, 0, -4, 0);
        g.Children.Add(gearButton);
        return g;
    }

    // -- cards ----------------------------------------------------------------------------------

    /// <summary>Mac <c>ModernCard</c>: 20 DIP title row (13 semibold, secondary) with an optional control at its right edge, the body 8 below.</summary>
    /// <param name="underlay">When given, lies behind the whole card interior (padding included), for highlights that reach past the body.</param>
    private static Grid CardFrame(string title, UIElement body, FrameworkElement? accessory = null, Canvas? underlay = null)
    {
        var stack = new StackPanel { Spacing = 8 };
        var titleRow = new Grid { Height = 20 };
        titleRow.Children.Add(Theme.AtBaseline(Theme.T(title, 13, Face.Text, Wt.SemiBold, Theme.Secondary), Theme.BaselineIn(20, (13, Face.Text))));
        if (accessory != null)
        {
            accessory.HorizontalAlignment = HorizontalAlignment.Right;
            accessory.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(accessory);
        }
        stack.Children.Add(titleRow);
        stack.Children.Add(body);
        if (underlay == null) return Theme.Card(stack);
        stack.Margin = new Thickness(Theme.CardPadding - 1);
        var inside = new Grid();
        inside.Children.Add(underlay);
        inside.Children.Add(stack);
        return Theme.Card(inside, new Thickness(0));
    }

    private static Grid Body(double height, params UIElement[] children)
    {
        var g = new Grid { Height = height };
        foreach (var c in children) g.Children.Add(c);
        return g;
    }

    private static Brush Toned(PaceTone tone, Brush neutral) => tone switch
    {
        PaceTone.Red => Theme.RedBrush,
        PaceTone.Amber => Theme.AmberBrush,
        _ => neutral,
    };

    // -- footer (136c–136j) -----------------------------------------------------------------------

    private UIElement Footer()
    {
        var g = new Grid { Height = 38, Padding = new Thickness(Theme.TextInset, 10, Theme.TextInset, 10) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

        if (model.IsConfigured)
        {
            bool expanded = model.Panel.DetailsExpanded;
            string detailsText = expanded ? "收起详情" : "展开详情";
            var label = Theme.T(detailsText, 13, Face.Text, Wt.Regular, Theme.Text);
            var chevron = Icons.Chevron(expanded, new SolidColorBrush(Theme.TextC(0.7)));
            chevron.VerticalAlignment = VerticalAlignment.Top;
            chevron.Margin = new Thickness(8, 9 - chevron.Height / 2, 0, 0);
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(Theme.AtBaseline(label, Theme.BaselineIn(18, (13, Face.Text))));
            left.Children.Add(chevron);
            var details = Bare(Sized(left, 18), "details", detailsText, ToggleDetails);
            details.HorizontalAlignment = HorizontalAlignment.Left;
            g.Children.Add(details);

            right.Children.Add(SyncButton());
            var sep = VRule(12);
            sep.Margin = new Thickness(10, 0, 10, 0);
            right.Children.Add(sep);
        }

        var power = Icons.Fluent(Icons.Power, 10, Theme.Secondary);
        var powerBox = new Grid { Width = 12, Height = 18, Background = Theme.Transparent };
        powerBox.Children.Add(power);
        right.Children.Add(Bare(powerBox, "quit", "退出 Vibe Usage", QuitFromFooter,
            Lights(Theme.Secondary, b => power.Foreground = b), "退出 Vibe Usage"));
        g.Children.Add(right);
        return g;
    }

    /// <summary>「同步用量」: usage only, never quotas (Mac <c>ModernSyncButton</c>). Narrator hears its state change.</summary>
    private Button SyncButton()
    {
        var label = SyncLabel.Make(model.Sync.Status, model.Sync.Message, model.LastSuccessfulSync, model.Now);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        double baseline = Theme.BaselineIn(18, (11, Face.Mono), (11, Face.Text));
        TextBlock text;
        string spoken;
        string help = "同步用量";
        Action<bool>? hover = null;
        switch (label)
        {
            case SyncLabel.Syncing:
                content.Children.Add(Icons.Spinner(12));
                text = Theme.T("同步中", 11, Face.Text, Wt.Regular, Theme.Secondary);
                spoken = "同步中";
                break;
            case SyncLabel.Failed failed:
                content.Children.Add(Icons.Alert(Theme.RedBrush));
                text = Theme.Block(Theme.R("同步出错", 11, Face.Text, Wt.Regular, Theme.Strong));
                if (failed.Reason.Length > 0) text.Inlines.Add(Theme.R("  " + failed.Reason, 11, Face.Text, Wt.Regular, Theme.Secondary));
                text.Inlines.Add(Theme.R("  重试", 11, Face.Text, Wt.Medium, Theme.Text));
                text.MaxWidth = 300;
                text.TextTrimming = TextTrimming.CharacterEllipsis;
                spoken = failed.Reason.Length > 0 ? $"同步出错，{failed.Reason}，重试" : "同步出错，重试";
                help = failed.Detail;
                break;
            default:
            {
                var icon = Icons.Sort(Theme.Secondary);
                content.Children.Add(icon);
                text = label is SyncLabel.Synced synced
                    ? Theme.Block(Theme.R(synced.Number ?? "", 11, Face.Mono), Theme.R(synced.Text, 11))
                    : Theme.Block(Theme.R("还没同步过", 11));
                text.Foreground = Theme.Secondary;
                spoken = label is SyncLabel.Synced s ? (s.Number ?? "") + s.Text : "还没同步过";
                var t = text;
                hover = Lights(Theme.Secondary, b => t.Foreground = b, b => { foreach (var p in icon.Children.OfType<Path>()) p.Stroke = b; });
                break;
            }
        }
        content.Children.Add(Theme.AtBaseline(text, baseline));
        var button = Bare(Sized(content, 18), "sync", "同步用量，" + spoken, model.TriggerSync, hover, help);
        button.IsEnabled = label is not SyncLabel.Syncing;
        AutomationProperties.SetLiveSetting(button, AutomationLiveSetting.Polite);

        string kind = label.GetType().Name;
        if (lastSyncKind != null && lastSyncKind != kind && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            DispatcherQueue.TryEnqueue(() =>
                FrameworkElementAutomationPeer.CreatePeerForElement(button)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
        }
        if (lastSyncKind != kind) ShellLog.Write($"sync label {kind}");
        lastSyncKind = kind;
        return button;
    }

    // -- small parts ------------------------------------------------------------------------------

    /// <summary>
    /// A chrome-less button around drawn content: keyboard focus, Enter/Space
    /// and Narrator as a normal Windows button; the pointer brightens it the
    /// Mac way (<paramref name="hover"/>).
    /// </summary>
    private Button Bare(UIElement content, string key, string name, Action click, Action<bool>? hover = null, string? tooltip = null)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.Resources["BareButtonStyle"],
            UseSystemFocusVisuals = showFocusVisuals,
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(b, name);
        if (tooltip != null)
        {
            var tip = new ToolTip { Content = tooltip };
            tip.Opened += (_, _) => Note("tooltip", key);
            ToolTipService.SetToolTip(b, tip);
        }
        b.Click += (_, _) =>
        {
            focusKey = key;
            focusByKeyboard = b.FocusState == FocusState.Keyboard;
            ShellLog.Write($"click {key}");
            click();
        };
        b.PointerEntered += (_, _) =>
        {
            Note("hover", key);
            hover?.Invoke(true);
        };
        if (hover != null)
        {
            b.PointerExited += (_, _) => hover(false);
            b.PointerCanceled += (_, _) => hover(false);
        }
        Focusable(b, key);
        return b;
    }

    /// <summary>Text and icons that light to the primary colour under the pointer (Mac <c>ModernTextButtonStyle</c>).</summary>
    private static Action<bool> Lights(Brush rest, params Action<Brush>[] setters) => on =>
    {
        foreach (var set in setters) set(on ? Theme.Text : rest);
    };

    private static Grid Sized(UIElement child, double height)
    {
        var g = new Grid { Height = height, Background = Theme.Transparent };
        g.Children.Add(child);
        return g;
    }

    private static Rectangle VRule(double height) => new()
    {
        Width = 1,
        Height = height,
        Fill = Theme.Separator,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static FrameworkElement Placed(FrameworkElement e, double left, double top)
    {
        e.HorizontalAlignment = HorizontalAlignment.Left;
        e.VerticalAlignment = VerticalAlignment.Top;
        e.Margin = new Thickness(left, top, 0, 0);
        return e;
    }
}
