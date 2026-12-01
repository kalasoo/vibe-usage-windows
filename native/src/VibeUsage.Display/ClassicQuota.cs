namespace VibeUsage.Display;

public static class ClassicQuota
{
    public static string PercentText(double used, QuotaDisplayMode mode)
    {
        double value = mode.Percent(used);
        if (value <= 0) return "0%";
        if (value < 0.05) return mode == QuotaDisplayMode.Remaining ? "<0.1%" : "0%";
        if (value < 1) return value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "%";
        if (mode == QuotaDisplayMode.Used && value is >= 99.5 and < 100) return ">99%";
        return $"{QuotaFormat.Round(value)}%";
    }

    public static string BreakdownText(double used, QuotaDisplayMode mode) =>
        (mode == QuotaDisplayMode.Remaining ? "已使用 " : "") + PercentText(used, QuotaDisplayMode.Used);

    public static IEnumerable<QuotaMeter> Meters(QuotaSnapshot s)
    {
        if (s.Meters.Count > 0)
        {
            foreach (var (meter, duration) in s.Meters.Select(QuotaPanelMeter.Canonical).OrderBy(p => p.Duration ?? double.PositiveInfinity))
                yield return meter.Label != "Month" && meter.Window.WindowSeconds == null
                    ? meter with { Window = meter.Window with { WindowSeconds = duration } } : meter;
            yield break;
        }
        if (s.FiveHour != null) yield return new("5h", "5h", s.FiveHour);
        if (s.SevenDay != null) yield return new("7d", "7d", s.SevenDay);
    }

    public static string? FiveHourPlaceholder(QuotaSnapshot s, bool unenforced)
    {
        if (s.Provider != Provider.Codex || s.FiveHour != null || s.Meters.Count > 0) return null;
        return s.PlanLabel?.ToLowerInvariant() switch {
            "pro" or "prolite" => "不限额",
            "business" or "business prolite" or "plus" => unenforced ? "不限额" : "近 5 小时无活动",
            _ => null };
    }

    public static string Status(QuotaSnapshot s, string name, bool refreshing, bool detected, ZCodeRegion region, string? rawError)
    {
        if (s.Status == QuotaStatus.Error) return rawError ?? "";
        if (s.Status == QuotaStatus.Disabled) return "订阅配额未启用";
        if (s.Status == QuotaStatus.Unauthorized) return QuotaReading.AuthorizationText(s, region);
        if (s.Status == QuotaStatus.RetryableError) return QuotaReading.FailureText(s) ?? "暂时读不到额度";
        if (refreshing) return "正在读取订阅配额…";
        if (s.SignIn is { } login) return login == CursorSignIn.Required ? "需要登录 Cursor" : "Cursor 登录已失效";
        if (s.EmptyReason == EmptyReason.LimitReached) return "额度已用满 · 等待重置";
        if (s.EmptyReason == EmptyReason.NotEntitled) return "未订阅 " + name;
        if (s.EmptyReason != null) return QuotaReading.Resolve(s with { LiveFailure = null }, false, detected, region).Title!;
        if (QuotaReading.FailureText(s) is { } failure) return failure;
        if (s.SourceLabel != null) return "桌面额度记录缺失、过期或账号不明确";
        return QuotaReading.Resolve(s, false, detected, region).Title ?? "尚未读取";
    }

    public static string? Source(QuotaSnapshot s) => s.SourceLabel ?? (s.Status switch {
        QuotaStatus.RetryableError => "来源：" + (s.Source switch {
            QuotaSource.DesktopRecord => "Claude 桌面端记录", QuotaSource.LocalLog => "本地日志", QuotaSource.Cache => "缓存", _ => "实时读取" }),
        QuotaStatus.Ok => QuotaReading.SourceNote(s), _ => null });
}
