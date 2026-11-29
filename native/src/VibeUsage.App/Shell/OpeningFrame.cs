using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace VibeUsage.App.Shell;

internal sealed class OpeningFrame(Func<object?> arrangedCard, Func<Task> present, Action<double, int, bool> reveal)
{
    private object? pendingCard;
    private int generation;
    private int attempts;
    private long? started;

    public async Task RenderedAsync()
    {
        var card = arrangedCard();
        if (card == null || card == pendingCard) return;
        pendingCard = card;
        int thisWait = ++generation;
        attempts++;
        started ??= Stopwatch.GetTimestamp();
        // Replacing the card must not restart the opening's timeout.
        var remaining = TimeSpan.FromMilliseconds(300) - Stopwatch.GetElapsedTime(started.Value);
        bool timedOut = remaining <= TimeSpan.Zero;
        if (!timedOut)
        {
            try { await present().WaitAsync(remaining); }
            catch (TimeoutException) { timedOut = true; }
        }
        if (thisWait != generation) return;
        pendingCard = null;
        // A backend reply can replace the tree before its next Rendered event.
        if (card == arrangedCard()) reveal(Stopwatch.GetElapsedTime(started.Value).TotalMilliseconds, attempts, timedOut);
    }

    public void Cancel()
    {
        generation++;
        attempts = 0;
        pendingCard = null;
        started = null;
    }
}
