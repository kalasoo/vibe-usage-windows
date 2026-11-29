using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class OpeningFrameTests
{
    [Fact]
    public async Task StalledPresentationRevealsOnceAfterAbout300Ms()
    {
        var card = new object();
        var present = new TaskCompletionSource();
        var reveals = new List<(double Elapsed, bool TimedOut)>();
        var opening = new OpeningFrame(() => card, () => present.Task, (elapsed, _, timedOut) => reveals.Add((elapsed, timedOut)));

        var wait = opening.RenderedAsync();
        Assert.Empty(reveals);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        var reveal = Assert.Single(reveals);
        Assert.True(reveal.TimedOut);
        Assert.InRange(reveal.Elapsed, 275, 1000);

        present.SetResult();
        Assert.Single(reveals);
    }

    [Fact]
    public async Task ReplacedCardCannotRevealOnTimeoutAndItsReplacementUsesTheSameDeadline()
    {
        var card = new object();
        var present = new TaskCompletionSource();
        var reveals = new List<object>();
        var opening = new OpeningFrame(() => card, () => present.Task, (_, _, _) => reveals.Add(card));

        var oldWait = opening.RenderedAsync();
        card = new object();
        await oldWait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(reveals);

        // The replacement's first Rendered event arrives after the deadline.
        await opening.RenderedAsync().WaitAsync(TimeSpan.FromMilliseconds(150));
        Assert.Same(card, Assert.Single(reveals));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuiltCardNeedsItsOwnPresentation(bool nextFrameAlreadyRendered)
    {
        object? card = null;
        var waits = new Queue<TaskCompletionSource>();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        waits.Enqueue(first);
        waits.Enqueue(second);
        var reveals = new List<int>();
        var opening = new OpeningFrame(() => card, () => waits.Dequeue().Task, (_, attempts, timedOut) =>
        {
            Assert.False(timedOut);
            reveals.Add(attempts);
        });
        await opening.RenderedAsync(); // layout is still empty
        card = new object();
        var oldWait = opening.RenderedAsync();
        await opening.RenderedAsync(); // another tick for the same tree
        card = new object(); // usage arrived while the compositor was busy
        var newWait = nextFrameAlreadyRendered ? opening.RenderedAsync() : Task.CompletedTask;
        first.SetResult();
        await oldWait;
        Assert.Empty(reveals);
        if (!nextFrameAlreadyRendered) newWait = opening.RenderedAsync();
        second.SetResult();
        await newWait;
        Assert.Equal(2, Assert.Single(reveals));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HideAndImmediateReopenIgnoreTheOldWait(bool oldWaitTimesOut)
    {
        var card = new object();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var present = first;
        var reveals = new List<int>();
        var opening = new OpeningFrame(() => card, () => present.Task, (_, attempts, _) => reveals.Add(attempts));
        var oldWait = opening.RenderedAsync();
        opening.Cancel();
        present = second;
        var newWait = opening.RenderedAsync();
        second.SetResult();
        await newWait;
        Assert.Equal(1, Assert.Single(reveals));
        if (!oldWaitTimesOut) first.SetResult();
        await oldWait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, Assert.Single(reveals));
    }
}
