using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class PanelWindowRegionTests
{
    public PanelWindowRegionTests() => ShellLog.UseDirectory(Path.Combine(Path.GetTempPath(), "vu-app-tests"));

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

    [Theory]
    [InlineData(1, 8, 224, 478, 1026)]
    [InlineData(1.5, 12, 91, 174, 999)]
    public async Task DetailClipFollowsEachPresentedFrame(double dpi, int top, int mid, int end, int bottom)
    {
        var applied = new List<PanelRegion>();
        var clip = new PanelFrameClip(applied.Add);
        PanelRegion At(int y) => PanelRegion.ForPose(new Box(10 * dpi, y, 520 * dpi, bottom - y), Vector3.Zero, dpi, 1);
        var expanded = At(top);
        var moving = At(mid);
        var collapsed = At(end);
        clip.Place(collapsed, detail: false);
        clip.Place(moving, detail: true);
        Assert.Equal(moving, applied[^1]);
        clip.Place(expanded, detail: true);
        Assert.Equal(expanded, applied[^1]);
        Assert.False(clip.Pending);

        var previous = expanded;
        foreach (var next in new[] { moving, collapsed })
        {
            clip.Place(next, detail: true);
            var present = new TaskCompletionSource<bool>();
            var wait = clip.RenderedAsync(() => present.Task);
            Assert.True(clip.Pending);
            Assert.Equal(previous, applied[^1]);
            present.SetResult(true);
            await wait;
            Assert.Equal(next, applied[^1]);
            Assert.False(clip.Pending);
            previous = next;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPresentationStillAppliesTheDetailFrame(bool faulted)
    {
        var applied = new List<PanelRegion>();
        var clip = new PanelFrameClip(applied.Add);
        var expanded = new PanelRegion(4, 4, 536, 1034, 28);
        var moving = expanded with { Top = 220 };
        clip.Place(expanded, detail: false);
        clip.Place(moving, detail: true);
        await clip.RenderedAsync(() => faulted
            ? Task.FromException<bool>(new InvalidOperationException())
            : Task.FromResult(false));
        Assert.False(clip.Pending);
        Assert.Equal(moving, applied[^1]);
    }

    [Fact]
    public async Task DetailCollapseFinishesWithoutPresentationAcknowledgements()
    {
        var applied = new List<PanelRegion>();
        var clip = new PanelFrameClip(applied.Add);
        var expanded = new PanelRegion(4, 4, 536, 1034, 28);
        var collapsed = expanded with { Top = 474 };
        var neverPresented = new TaskCompletionSource<bool>();
        clip.Place(expanded, detail: false);

        foreach (var frame in new[] { expanded with { Top = 220 }, collapsed })
        {
            clip.Place(frame, detail: true);
            Assert.True(clip.Pending);
            await clip.RenderedAsync(() => neverPresented.Task).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(clip.Pending);
            Assert.Equal(frame, applied[^1]);
        }
    }

    [Fact]
    public async Task AnOldWaitCannotReclipAReopenedPanel()
    {
        var applied = new List<PanelRegion>();
        var clip = new PanelFrameClip(applied.Add);
        var expanded = new PanelRegion(4, 4, 536, 1034, 28);
        var moving = expanded with { Top = 220 };
        clip.Place(expanded, detail: false);
        clip.Place(moving, detail: true);
        var present = new TaskCompletionSource<bool>();
        var wait = clip.RenderedAsync(() => present.Task);
        clip.Reset();
        clip.Place(expanded, detail: false);
        clip.Place(moving, detail: true); // same geometry, new presentation
        var reopened = new TaskCompletionSource<bool>();
        var newWait = clip.RenderedAsync(() => reopened.Task);
        present.SetResult(true);
        await wait;
        Assert.True(clip.Pending);
        Assert.Equal(expanded, applied[^1]);
        reopened.SetResult(true);
        await newWait;
        Assert.Equal(moving, applied[^1]);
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
