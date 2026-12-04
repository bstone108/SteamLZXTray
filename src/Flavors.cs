namespace SteamLZXTray;

/// <summary>
/// How a release is packaged: the self-contained exe bundles the .NET 8 runtime; the framework-dependent exe is smaller
/// and needs the installed .NET 8 Desktop Runtime. Embedded in each exe at build time (<see cref="AppInfo.Flavor"/>).
/// An exe with no flavor stamp (builds through 2026.11.28.20) is treated as self-contained.
/// </summary>
internal enum AppFlavor
{
    SelfContained,
    Framework,
}

/// <summary>Parse/format for the flavor stamp and the GitHub release asset names that go with each flavor.</summary>
internal static class Flavors
{
    public const string SelfContainedToken = "selfcontained";
    public const string FrameworkToken = "framework";

    /// <summary>The self-contained release exe. Older builds look this name up exactly, so it must stay unchanged.</summary>
    public const string SelfContainedExe = "SteamLZXTray.exe";
    /// <summary>The framework-dependent release exe (needs the .NET 8 Desktop Runtime).</summary>
    public const string FrameworkExe = "SteamLZXTray-framework.exe";

    public static string Format(AppFlavor flavor) => flavor == AppFlavor.Framework ? FrameworkToken : SelfContainedToken;

    /// <summary>
    /// Reads a flavor stamp such as "framework", "selfcontained", or "flavor=framework" (the exe Comments field).
    /// Missing or unrecognized values are self-contained, so pre-flavor builds keep their original meaning.
    /// </summary>
    public static AppFlavor Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return AppFlavor.SelfContained;
        s = s.Trim();
        int i = s.IndexOf("flavor=", StringComparison.OrdinalIgnoreCase);
        if (i >= 0)
        {
            s = s[(i + "flavor=".Length)..].Trim();
            int end = s.IndexOfAny(new[] { ' ', ';', ',', '\r', '\n', '\t' });
            if (end >= 0) s = s[..end];
        }
        return s.Equals(FrameworkToken, StringComparison.OrdinalIgnoreCase)
            || s.Equals("framework-dependent", StringComparison.OrdinalIgnoreCase)
            ? AppFlavor.Framework
            : AppFlavor.SelfContained;
    }

    public static string ReleaseExeName(AppFlavor flavor) =>
        flavor == AppFlavor.Framework ? FrameworkExe : SelfContainedExe;

    /// <summary>The SHA256 of <paramref name="fileName"/> in a SHA256SUMS file, or null if that name is not listed.</summary>
    public static string? HashOf(string sumsText, string fileName)
    {
        foreach (var raw in sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) continue;
            string name = Path.GetFileName(parts[1].Trim().TrimStart('*').Trim());
            string hash = parts[0].Trim().ToLowerInvariant();
            if (hash.Length == 64 && name.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return hash;
        }
        return null;
    }

    /// <summary>A SHA256SUMS file for a staged copy, always named SteamLZXTray.exe at the install/stage path.</summary>
    public static string LocalSums(string hash) => hash.ToLowerInvariant() + "  " + SelfContainedExe + "\n";

    /// <summary>True if <paramref name="offer"/> should replace <paramref name="current"/> (higher version, or same version and the other flavor).</summary>
    public static bool Prefer(Version offer, AppFlavor offerFlavor, Version current, AppFlavor currentFlavor) =>
        offer > current || (offer == current && offerFlavor != currentFlavor);
}
