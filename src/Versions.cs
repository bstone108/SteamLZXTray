namespace SteamLZXTray;

/// <summary>Release versions (YYYY.MM.DD.BB, optionally with a leading v) as comparable <see cref="Version"/>s.</summary>
internal static class Versions
{
    /// <summary>4 numeric parts, or null (prerelease-style strings with - or + are never treated as releases).</summary>
    public static Version? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        if (s.IndexOfAny(new[] { '-', '+' }) >= 0) return null;
        var parts = s.Split('.');
        if (parts.Length != 4) return null;
        var n = new int[4];
        for (int i = 0; i < 4; i++) if (!int.TryParse(parts[i], out n[i]) || n[i] < 0) return null;
        return new Version(n[0], n[1], n[2], n[3]);
    }

    /// <summary>Zero-padded display form: 2026.11.29.01.</summary>
    public static string Format(Version v) => $"{v.Major}.{v.Minor:00}.{v.Build:00}.{v.Revision:00}";
}
