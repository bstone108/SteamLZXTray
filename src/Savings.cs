namespace SteamLZXTray;

/// <summary>Real per-game figures: files currently WOF-LZX compressed, and logical size minus size on disk for them.</summary>
internal sealed class GameSavings
{
    public long Files { get; set; }
    public long SavedBytes { get; set; }
}

/// <summary>Pure helpers for the Total figures and the 7-day full-scan schedule.</summary>
internal static class SavingsMath
{
    /// <summary>Upgrade seed: the day .11 was cut counts as the last full scan, so the next one is 2026-12-05.</summary>
    public const string SeedFullScanDate = "2026-11-28";
    public const int FullScanIntervalDays = 7;

    public static (long Files, long SavedBytes) Total(IEnumerable<GameSavings>? games)
    {
        long f = 0, b = 0;
        if (games != null)
            foreach (var g in games) { if (g == null) continue; f += Math.Max(0, g.Files); b += Math.Max(0, g.SavedBytes); }
        return (f, b);
    }

    public static string FormatDate(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryParseDate(string? s, out DateOnly d) =>
        DateOnly.TryParseExact(s?.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out d);

    /// <summary>A missing or unreadable date is seeded (migration); a valid one is kept.</summary>
    public static string MigrateLastFullScanDate(string? existing) =>
        TryParseDate(existing, out var d) ? FormatDate(d) : SeedFullScanDate;

    /// <summary>True when at least <paramref name="days"/> calendar days have passed since the last full scan.</summary>
    public static bool FullScanDue(string? lastFullScanDate, DateOnly today, int days = FullScanIntervalDays)
    {
        if (!TryParseDate(lastFullScanDate, out var last)) return true;
        return today.DayNumber - last.DayNumber >= days;
    }

    /// <summary>The next full scan date (for display or tests).</summary>
    public static DateOnly NextFullScanDate(string? lastFullScanDate, int days = FullScanIntervalDays) =>
        TryParseDate(lastFullScanDate, out var last) ? last.AddDays(days) : DateOnly.Parse(SeedFullScanDate).AddDays(days);

    /// <summary>Today's date in America/Chicago (the app's versioning and schedule zone), regardless of the PC's zone.</summary>
    public static DateOnly ChicagoToday(DateTime utcNow)
    {
        TimeZoneInfo? tz = null;
        foreach (var id in new[] { "America/Chicago", "Central Standard Time" })
        {
            try { tz = TimeZoneInfo.FindSystemTimeZoneById(id); break; } catch { }
        }
        DateTime t = tz != null ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), tz) : utcNow.AddHours(-6);
        return DateOnly.FromDateTime(t);
    }
}
