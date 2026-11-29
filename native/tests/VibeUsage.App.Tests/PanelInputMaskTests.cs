using System.Collections.Generic;
using VibeUsage.App.Shell;
using Xunit;

namespace VibeUsage.App.Tests;

public class PanelInputMaskTests
{
    [Fact]
    public void FailedFramesLogOnceAndTheSameMaskCanBeRetried()
    {
        using var mask = new PanelInputMask();
        var logs = new List<string>();
        var first = new Box(0, 0, 100, 100);
        var next = new Box(2, 2, 96, 96);
        mask.FinishUpdate(first, 8, null, logs.Add);

        mask.FinishUpdate(next, 8, 87, logs.Add);
        mask.FinishUpdate(next, 8, 87, logs.Add);
        Assert.Equal((first, 8), mask.Painted);
        Assert.Contains("87", Assert.Single(logs));

        mask.FinishUpdate(next, 8, null, logs.Add);
        Assert.Equal((next, 8), mask.Painted);
        mask.FinishUpdate(first, 8, 1400, logs.Add);
        Assert.Equal(2, logs.Count);
        Assert.Contains("1400", logs[1]);
    }
}
