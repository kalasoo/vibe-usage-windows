using System.Collections.Generic;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class OpeningFrameTests
{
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
        var opening = new OpeningFrame(() => card, () => waits.Dequeue().Task, (_, attempts) => reveals.Add(attempts));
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

    [Fact]
    public async Task HideAndImmediateReopenIgnoreTheLateCompletion()
    {
        var card = new object();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var present = first;
        var reveals = new List<int>();
        var opening = new OpeningFrame(() => card, () => present.Task, (_, attempts) => reveals.Add(attempts));
        var oldWait = opening.RenderedAsync();
        opening.Cancel();
        present = second;
        var newWait = opening.RenderedAsync();
        second.SetResult();
        await newWait;
        Assert.Equal(1, Assert.Single(reveals));
        first.SetResult();
        await oldWait;
        Assert.Equal(1, Assert.Single(reveals));
    }
}
