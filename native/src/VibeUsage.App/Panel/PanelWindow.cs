using System;
using System.Collections.Generic;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VirtualKey = Windows.System.VirtualKey;
using WinRT.Interop;

namespace VibeUsage.App.Panel;

/// <summary>
/// The tray panel window: the Mac new panel's container (<c>ModernPanelView</c>):
/// header and 概览 row on top and the footer stay put, the cards between them
/// take their natural height and scroll when the screen is too short; 520 DIP
/// wide; dark only. Window behaviour (where, when it opens and closes) is in
/// <see cref="FlyoutController"/>; this class only draws and reports.
/// No title bar, not resizable, not in the taskbar or Alt+Tab, always on top
/// while shown, with rounded corners and the Mac panel's faint edge.
/// </summary>
internal sealed partial class PanelWindow : Window
{
    public const double WidthDip = Theme.PanelWidth;

    private readonly AppModel model;
    private readonly LaunchOptions options;
    private readonly Grid root;
    private readonly Grid headerHost = new();
    private readonly Grid rowHost = new();
    private readonly Grid footerHost = new();
    private readonly ScrollViewer scroller;
    private readonly StackPanel cards;
    private readonly HashSet<string> notedThisOpen = [];
    private DispatcherQueueTimer? clock;
    private bool firstOpen = true;

    public IntPtr Hwnd { get; }

    /// <summary>Set before quitting so the Alt+F4 handling doesn't veto the real close.</summary>
    public bool AllowClose { get; set; }

    public event Action? ContentHeightChanged;
    public event Action<bool>? DetailsToggled;
    public event Action<Settings.SettingsDestination>? SettingsRequested;

    public PanelWindow(AppModel model, LaunchOptions options)
    {
        this.model = model;
        this.options = options;
        frameClip = new(shape => windowRegion.Place(Hwnd, shape));
        Title = AppIdentity.Product;

        root = new Grid
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(Theme.Panel),
            CornerRadius = new CornerRadius(PanelRegion.CornerRadius),
            Language = "zh-CN",
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cards = new StackPanel { Padding = new Thickness(Theme.CardInset, 0, Theme.CardInset, 0), Spacing = Theme.CardSpacing };
        // The scroll bar overlays the cards, so they stay put whether or not the middle scrolls (Mac: scrollIndicators(.never)).
        scroller = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = cards,
        };
        AutomationProperties.SetName(scroller, "Vibe Usage");
        Grid.SetRow(headerHost, 0);
        Grid.SetRow(rowHost, 1);
        Grid.SetRow(scroller, 2);
        Grid.SetRow(footerHost, 3);
        root.Children.Add(headerHost);
        root.Children.Add(rowHost);
        root.Children.Add(scroller);
        root.Children.Add(footerHost);
        // Above every card and the scroller: the allowance tooltip and the dragged round button.
        Grid.SetRowSpan(overlay, 4);
        root.Children.Add(overlay);
        // The filter menu and the details' 「其余 N 个」 list, which take clicks.
        Grid.SetRowSpan(popups, 4);
        popups.Children.Add(remainderLayer);
        popups.Children.Add(menuLayer);
        root.Children.Add(popups);
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => DismissRemainder(e.GetCurrentPoint(root).Position)), true);
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => DismissClassicFilter(e.OriginalSource as DependencyObject)), true);
        Content = CreateSurface();

        root.PreviewKeyDown += (_, _) => SetFocusVisuals(true);
        root.KeyDown += OnKeyDown;
        root.Loaded += (_, _) => ShellLog.Write("panel content loaded");
        foreach (var part in new FrameworkElement[] { cards, rowHost, footerHost, headerHost })
            part.SizeChanged += (_, _) => ContentHeightChanged?.Invoke();
        scroller.ViewChanged += (_, e) =>
        {
            if (tooltip != null) PlaceTooltip();
            if (openRemainder != null) RenderRemainder();
            HideUsageFloat();
            if (!e.IsIntermediate && scroller.VerticalOffset > 0) Note("scroll", $"offset={scroller.VerticalOffset:0}");
        };
        root.SizeChanged += (_, _) => { if (tooltip != null) PlaceTooltip(); };

        Hwnd = WindowNative.GetWindowHandle(this);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Closing += (_, e) =>
        {
            if (AllowClose) return;
            e.Cancel = true;
            CloseRequested?.Invoke("alt-f4");
        };
        SystemBackdrop = new WinUIEx.TransparentTintBackdrop();
        Win32.ConfigurePanelHost(Hwnd);
        Closed += (_, _) => StopPop();

        ApplyUsageScene();
        model.PanelChanged += Render;
        Render();
    }

    // -- window behaviour ---------------------------------------------------------------------

    /// <summary>Natural height of the whole panel at the fixed width, in DIPs.</summary>
    public double MeasureDesiredHeightDip()
    {
        if (model.Classic) return 620;
        root.Measure(new Windows.Foundation.Size(WidthDip, double.PositiveInfinity));
        double height = root.DesiredSize.Height;
        if (retainDetails && !model.Panel.DetailsExpanded && cards.Children.Contains(detailHost))
            height -= detailHost.DesiredSize.Height + Theme.CardSpacing;
        return Math.Ceiling(height);
    }

    // Render creates a new header and two main cards. Their hosts keep the
    // previous open's size, so check the current children after arrangement.
    // Even a usage-only refresh replaces the second card, so it identifies
    // the version of the tree that passed this layout check.
    public UIElement? ArrangedOpeningCard => headerHost.Children[0].ActualSize.Y > 0
        && cards.Children.Count >= 2 && cards.Children[0].ActualSize.Y > 0 && cards.Children[1].ActualSize.Y > 0 ? cards.Children[1] : null;

    /// <summary>
    /// Called on every real open, after the model reset the navigation. The
    /// CI switches (--test-expand, --test-scroll-end) apply to the first open only.
    /// </summary>
    public void PrepareForOpen()
    {
        notedThisOpen.Clear();
        CloseMenu(redraw: false);
        focusKey = null;
        hoveredOverviewRow = null;
        hoveredDetailRow = null;
        quotaExpanded = false;
        quotaShownDetail = null;
        bool scrollEnd = false;
        if (firstOpen)
        {
            firstOpen = false;
            if (options.Expand) model.Panel.DetailsExpanded = true;
            scrollEnd = options.ScrollEnd;
            // CI screenshots on the fake backend: the scene's selection, hover and fold, which a pointer would set.
            if (options.FakeBackend && DemoScenes.Find(options.Demo) is { } scene)
            {
                model.Panel.SelectedSubscription = scene.Selected;
                quotaShownDetail = scene.Selected;
                hoveredOverviewRow = scene.HoveredOverviewRow;
                hoveredDetailRow = scene.HoveredDetailRow;
                quotaExpanded = scene.Expanded;
                model.Panel.Hero = scene.Hero;
                hoveredSlot = scene.HoveredSlot;
                heroHovered = scene.HeroHovered;
                activityHovered = scene.ActivityHovered;
                if (scene.DetailsExpanded) model.Panel.DetailsExpanded = true;
                foreach (var card in scene.CostCards) model.Panel[card] = VibeUsage.Display.Metric.Cost;
                openRemainder = scene.OpenRemainder;
                if (scene.MenuOpen)
                {
                    model.Panel.FilterMenuOpen = true;
                    submenu = scene.Submenu;
                    if (scene.Submenu == "time" && model.Panel.Range.Period != VibeUsage.Display.Period.Custom) customDraft = null;
                    foreach (var family in scene.ExpandedFamilies) expandedFamilies.Add(family);
                }
                pendingSwitch = scene.SwitchTo;
                scrollEnd |= scene.DetailsExpanded;
            }
        }
        Render();
        scroller.ChangeView(null, 0, null, true);
        if (scrollEnd)
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => scroller.ChangeView(null, scroller.ScrollableHeight, null, true));
        StartClock();
    }

    /// <summary>The panel was hidden.</summary>
    public void OnHidden()
    {
        CloseMenu(redraw: false);
        StopPop();
        CompositionTarget.Rendered -= OnDetailRendered;
        frameClip.Reset();
        clock?.Stop();
        if (drag != null) EndDrag();
        HideTooltip();
    }

    /// <summary>
    /// 「N 分钟前同步」 and the quota pace move on while the panel is up (Mac:
    /// TimelineView every 30 s); past midnight the model reads the selected period again once.
    /// </summary>
    private void StartClock()
    {
        if (clock == null)
        {
            clock = DispatcherQueue.CreateTimer();
            clock.Interval = TimeSpan.FromSeconds(30);
            // Keep date controls mounted while the user is editing in either panel.
            clock.Tick += (_, _) =>
            {
                model.PanelClockTick();
                if (!model.Panel.FilterMenuOpen && !editingClassicDates) Render();
            };
        }
        clock.Start();
    }

    /// <summary>
    /// The panel was activated (keyboard open, a start of the exe): put the
    /// keyboard on the first control so Tab and Esc work; the focus ring only
    /// for keyboard opens.
    /// </summary>
    public void FocusFirst(bool ring)
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            string? key = focusables.ContainsKey("overview") ? "overview" : focusables.ContainsKey("web") ? "web" : null;
            if (key == null) return;
            bool ok = focusables[key].Focus(ring ? FocusState.Keyboard : FocusState.Pointer);
            ShellLog.Write($"focus {key} ring={ring} ok={ok}");
        });
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        // The first Esc closes only the filter menu.
        if (model.Panel.FilterMenuOpen)
        {
            CloseMenu();
            return;
        }
        CloseRequested?.Invoke("esc");
    }

    private VibeUsage.Display.Period? pendingSwitch;

    /// <summary>
    /// CI scenes on the fake backend, before the first open: the period (a
    /// custom one is the fixture's range), the filters and the units, which
    /// last for the session.
    /// </summary>
    private void ApplyUsageScene()
    {
        if (model.Classic || !options.FakeBackend || DemoScenes.Find(options.Demo) is not { } scene || model.Demo is not { } demo) return;
        model.Panel.Range = scene.Period == VibeUsage.Display.Period.Custom
            ? demo.Usage.CustomRange(scene.SingleCustomDay)
            : new VibeUsage.Display.UsageRange(scene.Period);
        model.Panel.Filters = new(scene.FilterSources, scene.FilterModels, scene.FilterHosts);
        if (scene.Cny)
        {
            model.Panel.Hero = VibeUsage.Display.Hero.Cost;
            model.Panel.ToggleHeroUnit();
        }
        if (scene.ChineseTokens)
        {
            model.Panel.Hero = VibeUsage.Display.Hero.Token;
            model.Panel.ToggleHeroUnit();
        }
    }

    /// <summary>134r: once the first period's figures are in, pick the scene's next period (whose read does not answer).</summary>
    private void ApplyPendingSwitch()
    {
        if (pendingSwitch is not { } next || model.Figures(model.Now).State != VibeUsage.Display.FiguresState.Current) return;
        pendingSwitch = null;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => model.SelectPeriod(new VibeUsage.Display.UsageRange(next)));
    }

    /// <summary>Logs the first hover, tooltip and scroll of each open (the CI checks them on the non-activated panel).</summary>
    private void Note(string kind, string detail)
    {
        if (notedThisOpen.Add(kind)) ShellLog.Write($"panel {kind} {detail}");
    }
}
