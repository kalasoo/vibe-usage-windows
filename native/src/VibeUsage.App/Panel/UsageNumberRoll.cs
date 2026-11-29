using System.Collections.Generic;
using System.Text.RegularExpressions;
using VibeUsage.Display;

namespace VibeUsage.App.Panel;

internal sealed record NumberRoll(string From, bool Increasing, long Started)
{
    public const int DurationMs = 280;

    // Align integers on units, fractions on tenths, and each duration on its
    // own unit: the minutes in "59m" still match the minutes in "1h 09m".
    public static (char Group, int Place)[] Places(string text)
    {
        var places = new (char, int)[text.Length];
        foreach (Match match in Regex.Matches(text, @"\d+(?:\.\d+)?[hms]?|[^\s]"))
        {
            string part = match.Value;
            char group = part[^1] is 'h' or 'm' or 's' ? part[^1] : '\0';
            int point = part.IndexOf('.');
            if (point < 0) point = group == '\0' ? part.Length : part.Length - 1;
            for (int i = 0; i < part.Length; i++)
                places[match.Index + i] = char.IsAsciiDigit(part[i])
                    ? (group, i < point ? point - 1 - i : point - i)
                    : (part[i], int.MinValue);
        }
        return places;
    }
}

/// The panel rebuilds its controls on every notification. Remember the selection's
/// first current reading and the original start time across those rebuilds.
internal sealed class UsageNumberRoll
{
    private readonly record struct View(long Account, int Presentation, Hero Hero, bool Cny, bool ChineseTokens);
    private View? view;
    private UsageRange? range;
    private UsageFilters filters = new();
    private Provider? subscription;
    private UsageFilters effective = new();
    private bool pending, rollsThisFrame, current;
    private readonly Dictionary<RecentRow, (string Text, double Amount, NumberRoll? Roll)> previous = [];

    public void Begin(UsagePanelState panel, UsageFilters applied, long account, FiguresState state, bool motion)
    {
        var next = new View(account, panel.Presentation, panel.Hero, panel.UsesCny, panel.UsesChineseTokens);
        if (view != next || !motion || state is FiguresState.Loading or FiguresState.Unavailable)
            Reset();
        else if (panel.Range != range || ((panel.Filters != filters || panel.SelectedSubscription != subscription)
            && (!effective.SameActivityConditions(applied) || !effective.Models.SetEquals(applied.Models))))
            pending = true;
        view = next;
        (range, filters, subscription, effective) = (panel.Range, panel.Filters, panel.SelectedSubscription, applied);
        current = state == FiguresState.Current;
        rollsThisFrame = pending && current;
        if (rollsThisFrame) pending = false;
    }

    public void Reset()
    {
        pending = rollsThisFrame = false;
        previous.Clear();
    }

    public NumberRoll? Read(RecentRow row, string? text, double? amount, long now)
    {
        if (text == null || amount == null)
        {
            previous.Remove(row);
            return null;
        }
        NumberRoll? roll = null;
        if (previous.TryGetValue(row, out var old))
        {
            if (current && !rollsThisFrame && old.Text == text && old.Roll is { } active && now - active.Started < NumberRoll.DurationMs)
                roll = active;
            else if (rollsThisFrame && old.Text != text && old.Amount != amount)
                roll = new(old.Text, amount > old.Amount, now);
        }
        previous[row] = (text, amount.Value, roll);
        return roll;
    }
}
