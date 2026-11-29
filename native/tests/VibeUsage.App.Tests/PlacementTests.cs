using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

// Cases carried over from the sample (poc/winui3-panel), which matched the Tauri prototype.
public class PlacementTests
{
    private static readonly Box M = new(0, 0, 1920, 1080);

    [Fact]
    public void BottomTaskbarOpensAboveTheIconInTheCorner()
    {
        var work = M with { H = 1032 };
        var icon = new Box(1820, 1040, 32, 40);
        var p = PanelPlacement.Place(M, work, icon, 380, 620, 1);
        Assert.Equal((TaskbarEdge.Bottom, false), (p.Edge, p.EdgeInferred));
        Assert.Equal(1032 - 6 - 620, p.Y);
        Assert.Equal(1920 - 8 - 380, p.X); // centred on the icon, clamped to the right margin
    }

    [Fact]
    public void UltrawideAtTwoHundredPercentMeasuresTheVisibleFrameInPhysicalPixels()
    {
        var monitor = new Box(0, 0, 5120, 2160);
        var work = monitor with { H = 2064 };
        var visible = PanelPlacement.Place(monitor, work, new Box(5056, 2072, 48, 64), 1040, 1100, 2);
        Assert.Equal(12, work.Bottom - (visible.Y + 1100));
        Assert.Equal(16, work.Right - (visible.X + 1040));
        Assert.Equal(2036, PanelPlacement.Height(1500, 2, 0, work.H, visible.Edge));
    }

    [Fact]
    public void IconNearTheMiddleCentresThePanelOnIt()
    {
        var work = M with { H = 1032 };
        var icon = new Box(900, 1040, 32, 40);
        var p = PanelPlacement.Place(M, work, icon, 380, 620, 1);
        Assert.Equal(916 - 190, p.X);
    }

    [Fact]
    public void OverflowFlyoutIconDoesNotPushThePanelUp()
    {
        var work = M with { H = 1032 };
        var iconInFlyout = new Box(1600, 900, 32, 32);
        var p = PanelPlacement.Place(M, work, iconInFlyout, 380, 620, 1);
        Assert.Equal(TaskbarEdge.Bottom, p.Edge);
        Assert.Equal(1032 - 6 - 620, p.Y);
    }

    [Fact]
    public void TopLeftAndRightTaskbars()
    {
        var top = M with { Y = 48, H = 1032 };
        var p = PanelPlacement.Place(M, top, new Box(1700, 4, 32, 40), 380, 620, 1);
        Assert.Equal((TaskbarEdge.Top, 54.0), (p.Edge, p.Y));

        var left = M with { X = 60, W = 1860 };
        p = PanelPlacement.Place(M, left, new Box(10, 900, 40, 32), 380, 620, 1);
        Assert.Equal((TaskbarEdge.Left, 66.0), (p.Edge, p.X));
        Assert.Equal(1080 - 8 - 620, p.Y);

        var right = M with { W = 1860 };
        p = PanelPlacement.Place(M, right, new Box(1870, 300, 40, 32), 380, 620, 1);
        Assert.Equal((TaskbarEdge.Right, 1860.0 - 6 - 380), (p.Edge, p.X));
        Assert.Equal(8, p.Y);
    }

    [Fact]
    public void AutoHideTaskbarKeepsClearOfTheIcon()
    {
        var icon = new Box(1700, 1032, 32, 48);
        var p = PanelPlacement.Place(M, M, icon, 380, 620, 1);
        Assert.Equal((TaskbarEdge.Bottom, true), (p.Edge, p.EdgeInferred));
        Assert.Equal(1032 - 6 - 620, p.Y);
    }

    [Fact]
    public void UnknownIconGoesToTheNotificationCorner()
    {
        var work = M with { H = 1032 };
        var p = PanelPlacement.Place(M, work, null, 380, 620, 1);
        Assert.Equal(TaskbarEdge.Bottom, p.Edge);
        Assert.Equal((1920.0 - 8 - 380, 1032.0 - 6 - 620), (p.X, p.Y));
    }

    [Fact]
    public void SecondaryMonitorWithNegativeCoordinatesAndScaling()
    {
        var mon = new Box(-2880, 0, 2880, 1620); // 150% monitor left of the primary, physical px
        var work = mon with { H = 1548 };
        var p = PanelPlacement.Place(mon, work, new Box(-300, 1560, 48, 60), 570, 930, 1.5);
        Assert.True(p.X >= mon.X + 12 && p.X + 570 <= mon.Right - 12);
        Assert.Equal(1548 - 9 - 930, p.Y);
    }

    [Fact]
    public void GrowingKeepsTheEdgeAgainstTheTaskbar()
    {
        // 展开详情: the bottom (taskbar side) stays, the panel grows upwards.
        var work = M with { H = 1032 };
        var icon = new Box(1820, 1040, 32, 40);
        var collapsed = PanelPlacement.Place(M, work, icon, 536, 556, 1);
        var expanded = PanelPlacement.Place(M, work, icon, 536, 1008, 1);
        Assert.Equal(collapsed.Y + 556, expanded.Y + 1008);

        // Top taskbar: the top edge stays and the panel grows downwards.
        var top = M with { Y = 48, H = 1032 };
        var topIcon = new Box(1820, 4, 32, 40);
        Assert.Equal(PanelPlacement.Place(M, top, topIcon, 536, 556, 1).Y, PanelPlacement.Place(M, top, topIcon, 536, 900, 1).Y);
    }

    [Fact]
    public void HeightFollowsContentUpToTheWorkArea()
    {
        // 548 DIP collapsed at 150 %, plus a 1 px frame above and below.
        Assert.Equal(824, PanelPlacement.Height(548, 1.5, 2, 1548, TaskbarEdge.Bottom));
        // 1068 DIP expanded does not fit a 1032 px work area at 100 %: capped, the middle scrolls.
        Assert.Equal(1018, PanelPlacement.Height(1068, 1, 2, 1032, TaskbarEdge.Bottom));
    }

    [Fact]
    public void PanelLargerThanWorkAreaSticksToTheTopLeft()
    {
        var small = new Box(0, 0, 300, 500);
        var p = PanelPlacement.Place(small, small, null, 380, 620, 1);
        Assert.Equal((8.0, 8.0), (p.X, p.Y));
    }
}

public class TrayToggleGateTests
{
    [Fact]
    public void ClosedPanelOpensOnClick()
    {
        var g = new TrayToggleGate();
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_000, panelVisible: false, keyboard: false));
    }

    [Fact]
    public void OpenPanelClosesOnClickWhenTheTaskbarDidNotStealActivation()
    {
        var g = new TrayToggleGate();
        Assert.Equal(TrayToggleGate.Decision.Close, g.OnSelect(10_000, panelVisible: true, keyboard: false));
    }

    [Fact]
    public void ClickThatClosedThePanelOnMouseDownDoesNotReopenIt()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: true, fromTaskbar: true);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(10_120, false, false)); // mouse-up
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(11_000, false, false));    // next click opens
    }

    [Fact]
    public void SlowPressAndHoldOnTheIconIsStillTreatedAsClose()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: true, fromTaskbar: true);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(11_200, false, false));
    }

    [Fact]
    public void ButtonDownRightAfterAnAutoCloseMarksTheClickAsClose()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: null, fromTaskbar: true); // icon rect unknown
        g.OnButtonDown(10_050, panelVisible: false, cursorOnIcon: null);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(10_900, false, false));
    }

    [Fact]
    public void ClickingElsewhereThenTheIconDuringTheCloseOpens()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: false, fromTaskbar: false); // clicked the desktop
        g.OnButtonDown(10_030, panelVisible: false, cursorOnIcon: true);
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_070, false, false));
    }

    [Fact]
    public void TaskbarTouchCanCloseWhileTheMousePointerIsElsewhere()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: false, fromTaskbar: true);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(10_090, false, false));
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_180, false, false));
    }

    [Fact]
    public void MovingFromTheEmptyTaskbarToPressTheIconIsANewClick()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: false, fromTaskbar: true);
        g.OnButtonDown(10_080, panelVisible: false, cursorOnIcon: true);
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_120, false, false));
    }

    [Fact]
    public void VeryFastClickAfterAnUnlocatedAutoCloseIsSwallowed()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: null, fromTaskbar: true);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(10_200, false, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrayPressAndHoldWithAStaleCursorConsumesOnlyItsOwnRelease(bool downFirst)
    {
        var g = new TrayToggleGate();
        if (downFirst) g.OnButtonDown(10_000, panelVisible: true, cursorOnIcon: null);
        g.OnAutoClose(10_010, cursorOnIcon: false, fromTaskbar: true);
        if (!downFirst) g.OnButtonDown(10_020, panelVisible: false, cursorOnIcon: false);
        Assert.Equal(TrayToggleGate.Decision.Swallow, g.OnSelect(10_900, false, false));
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_990, false, false));
    }

    [Fact]
    public void StaleSwallowExpires()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: true, fromTaskbar: true); // icon dragged, no click followed
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_000 + TrayToggleGate.SwallowExpiryMs + 1, false, false));
    }

    [Fact]
    public void ResetAfterContextMenuForgetsPendingSwallow()
    {
        var g = new TrayToggleGate();
        g.OnAutoClose(10_000, cursorOnIcon: true, fromTaskbar: true); // right mouse-down closed the panel
        g.Reset();                                  // context menu shown
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_500, false, false));
    }

    [Fact]
    public void DuplicateKeySelectIsIgnored()
    {
        var g = new TrayToggleGate();
        Assert.Equal(TrayToggleGate.Decision.Open, g.OnSelect(10_000, false, keyboard: true));
        Assert.Equal(TrayToggleGate.Decision.IgnoreRepeat, g.OnSelect(10_050, true, keyboard: true));
        Assert.Equal(TrayToggleGate.Decision.Close, g.OnSelect(10_600, true, keyboard: true));
    }

    [Fact]
    public void SixClicksOneSecondApartAlternateAndEndClosed()
    {
        // Checklist step C9, with the taskbar stealing activation on every mouse-down while open.
        var g = new TrayToggleGate();
        bool visible = false;
        for (int i = 0; i < 6; i++)
        {
            long down = 10_000 + i * 1000;
            if (visible)
            {
                visible = false;
                g.OnAutoClose(down, cursorOnIcon: true, fromTaskbar: true);
            }
            g.OnButtonDown(down + 5, visible, cursorOnIcon: true);
            var d = g.OnSelect(down + 90, visible, false);
            if (d == TrayToggleGate.Decision.Open) visible = true;
            if (d == TrayToggleGate.Decision.Close) visible = false;
            Assert.Equal(i % 2 == 0, visible);
        }
        Assert.False(visible);
    }
}
