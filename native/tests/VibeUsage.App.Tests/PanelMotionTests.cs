using System;
using System.Collections.Generic;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class PanelMotionTests
{
    [Fact]
    public void OpenBecomesOpaqueBeforeSettlingAndCloseAccelerates()
    {
        var played = new List<Pop>();
        var motion = new PanelMotion((target, _) => played.Add(target), _ => Assert.Fail());
        motion.Play(true, true);
        motion.Play(false, true);
        Assert.Equal(new Pop(1, 1, 220, 154, new(.22f, 1), new(.36f, 1)), played[0]);
        Assert.Equal(new Pop(.94f, 0, 140, 140, new(.5f, 0), new(.9f, .4f)), played[1]);
        Assert.Equal(.9f, PanelMotion.InitialScale);
        Assert.Equal(4f, (1 - PanelMotion.InitialScale) * PanelMotion.PivotDistance, 4);
        Assert.Equal(2.4f, (1 - played[1].Scale) * PanelMotion.PivotDistance, 4);
    }

    [Fact]
    public void PopAdvancesBetweenFramesWithinTheSameMillisecond()
    {
        var open = PanelMotion.Open;
        foreach (int duration in new[] { open.TransformMs, open.FadeMs })
        {
            double first = PanelMotion.Progress(open, 8.25, duration);
            double next = PanelMotion.Progress(open, 8.75, duration);
            Assert.True(next > first);
        }
    }

    [Fact]
    public void TrayReopenOutlivesTheOldCloseCompletion()
    {
        var completions = new Queue<Action>();
        var motion = new PanelMotion((_, finish) => completions.Enqueue(finish), _ => Assert.Fail());
        int hides = 0;
        motion.Play(false, true, () => hides++);
        Assert.True(motion.Closing);
        motion.Play(true, true);
        completions.Dequeue()(); // DWM delivers the interrupted close's completion.
        Assert.False(motion.Closing);
        Assert.Equal(0, hides);
        motion.Play(false, true, () => hides++);
        completions.Dequeue()(); // Old open callback cannot complete the new close either.
        Assert.True(motion.Closing);
        completions.Dequeue()();
        Assert.False(motion.Closing);
        Assert.Equal(1, hides);
    }

    [Theory]
    [InlineData(TaskbarEdge.Bottom, true, 520, 640)]
    [InlineData(TaskbarEdge.Bottom, false, 0, 640)]
    [InlineData(TaskbarEdge.Top, true, 520, -40)]
    [InlineData(TaskbarEdge.Left, true, -40, 600)]
    [InlineData(TaskbarEdge.Right, false, 560, 0)]
    public void ScaleOriginFacesTheTrayCorner(TaskbarEdge edge, bool far, int x, int y)
    {
        Assert.Equal(new System.Numerics.Vector3(x, y, 0), PanelMotion.Pivot(edge, far, 520, 600));
    }

    [Fact]
    public void ReducedMotionSettlesEveryTransitionInTheRequest()
    {
        var snapped = new List<Pop>();
        var motion = new PanelMotion((_, _) => Assert.Fail(), snapped.Add);
        bool hidden = false;
        motion.Play(true, false);
        motion.Play(false, false, () =>
        {
            // A closing pose would shrink the still-visible HWND region.
            Assert.Equal([PanelMotion.Open], snapped);
            hidden = true;
        });
        Assert.True(hidden);
        Assert.Equal([PanelMotion.Open], snapped);
        Assert.False(motion.Closing);
        Assert.Equal(1, PanelMotion.DetailProgress(0, false));
        Assert.Equal(0, PanelMotion.DetailProgress(0, true));
        Assert.InRange(PanelMotion.DetailProgress(110, true), .96, .97);
        Assert.Equal(1, PanelMotion.DetailProgress(220, true));
    }
}
