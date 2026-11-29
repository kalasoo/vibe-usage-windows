using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class PanelWindowRegionTests
{
    [Theory]
    [InlineData(1, 10, 478, 520, 548, 4, 474, 536, 1034, 28)]
    [InlineData(1.5, 15, 174, 780, 825, 6, 168, 804, 1011, 42)]
    public void CollapsedOutlineKeepsTheShadowAndExcludesTheSpareHost(
        double dpi, int x, int y, int w, int h, int left, int top, int right, int bottom, int diameter)
    {
        var card = new Box(x, y, w, h);
        Assert.Equal(new PanelRegion(left, top, right, bottom, diameter),
            PanelRegion.ForPose(card, Vector3.Zero, dpi, 1));
    }

    [Fact]
    public void ScaledOutlineMovesAroundTheTrayPivotAndRoundsOutwards()
    {
        var card = new Box(15, 174, 780, 825);
        var pivot = PanelMotion.Pivot(TaskbarEdge.Bottom, true, 520, 550);
        Assert.Equal(new PanelRegion(55, 223, 804, 1014, 40), PanelRegion.ForPose(card, pivot, 1.5, .9375));
    }

    [Theory]
    [InlineData(1, 1382, 538, 1032, 478, 548)]
    [InlineData(1.5, 1113, 807, 1008, 174, 825)]
    public void VisibleShadowStopsAtTheClientEdgeThroughoutThePop(
        double dpi, int windowX, int width, int height, int cardTop, int cardHeight)
    {
        // Move the runner layout to a monitor with a nonzero screen origin.
        var window = new Win32.RECT { Left = windowX, Top = -200, Right = windowX + width, Bottom = -200 + height };
        var origin = new Win32.POINT(window.Left + 3, window.Top + 3);
        var client = new Win32.RECT { Right = width - 6, Bottom = height - 6 };
        var card = new Box(10 * dpi, cardTop, 520 * dpi, cardHeight);
        var pivot = PanelMotion.Pivot(TaskbarEdge.Bottom, true, 520, (float)(cardHeight / dpi));
        foreach (double scale in new[] { .9, .94, 1 })
        {
            var outline = PanelRegion.ForPose(card, pivot, dpi, scale);
            var clipped = outline.WithinClient(window, origin, client);
            var visible = clipped.ClientClip ?? Rectangle.FromLTRB(clipped.Left, clipped.Top, clipped.Right, clipped.Bottom);
            Assert.Equal(height - 3, visible.Bottom);
            Assert.Equal(outline.Top, visible.Top);
            Assert.Equal(outline.Left, visible.Left);
            Assert.True(visible.Contains((int)card.Cx, height - 4));
        }
    }

    [Theory]
    [InlineData(174)]
    [InlineData(88)]
    [InlineData(12)]
    public void DetailFramesFollowTheCurrentTopAndKeepTheFooter(int top)
    {
        var card = new Box(15, top, 780, 999 - top);
        var region = PanelRegion.ForPose(card, Vector3.Zero, 1.5, 1);
        Assert.Equal(top - 6, region.Top);
        Assert.Equal(1011, region.Bottom);
    }

    [Fact]
    public void FailedFramesLogOnceAndLeaveTheNewShapeEligibleForRetry()
    {
        var region = new PanelWindowRegion();
        var logs = new List<string>();
        var first = new PanelRegion(2, 2, 98, 98, 14);
        var next = first with { Top = 6 };
        region.FinishUpdate(first, null, logs.Add);
        region.FinishUpdate(next, "SetWindowRgn", logs.Add);
        region.FinishUpdate(next, "SetWindowRgn", logs.Add);
        Assert.Equal(first, region.Applied);
        Assert.Contains("SetWindowRgn", Assert.Single(logs));

        region.FinishUpdate(next, null, logs.Add);
        Assert.Equal(next, region.Applied);
        region.FinishUpdate(first, "CreateRoundRectRgn", logs.Add);
        Assert.Equal(2, logs.Count);
    }
}
