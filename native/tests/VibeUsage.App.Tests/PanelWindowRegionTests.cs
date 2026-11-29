using System.Collections.Generic;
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
