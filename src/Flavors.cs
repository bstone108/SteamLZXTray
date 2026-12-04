namespace SteamLZXTray;

/// <summary>
/// How a release is packaged: the self-contained exe bundles the .NET 8 runtime; the noframework exe is smaller
/// and needs the installed .NET 8 Desktop Runtime. Embedded in each exe at build time (<see cref="AppInfo.Flavor"/>).
/// An exe with no flavor stamp (builds through 2026.11.28.20) is treated as self-contained.
/// The noframework flavor was labeled "framework" in 2026.12.03.01–.04; both stamps are the same flavor.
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
    /// <summary>Stamp written by this build for the smaller, runtime-dependent flavor.</summary>
    public const string FrameworkToken = "noframework";
    /// <summary>Stamp written by 2026.12.03.01–.04; parsed as the same flavor as <see cref="FrameworkToken"/>.</summary>
    public const string LegacyFrameworkToken = "framework";

    /// <summary>The self-contained release exe. Older builds look this name up exactly, so it must stay unchanged.</summary>
    public const string SelfContainedExe = "SteamLZXTray.exe";
    /// <summary>The noframework release exe (needs the .NET 8 Desktop Runtime).</summary>
    public const string FrameworkExe = "SteamLZXTray-noframework.exe";
    /// <summary>Asset name used by 2026.12.03.02–.04. The transition release also publishes this name (identical bytes).</summary>
    public const string LegacyFrameworkExe = "SteamLZXTray-framework.exe";

    /// <summary>
    /// When true, a noframework updater also accepts the old SteamLZXTray-framework.exe asset name (tried after the new name).
    /// The transition release (2026.12.03.05) set this true and published both names; this release sets it false and publishes only the new name.
    /// </summary>
    public const bool AcceptLegacyFrameworkAsset = false;

    public static string Format(AppFlavor flavor) => flavor == AppFlavor.Framework ? FrameworkToken : SelfContainedToken;

    /// <summary>
    /// Reads a flavor stamp such as "noframework", "framework", "selfcontained", or "flavor=noframework"
    /// (the exe Comments field). "framework" and "framework-dependent" are aliases of noframework so older
    /// copies and this one treat each other as the same flavor. Missing or unrecognized values are
    /// self-contained, so pre-flavor builds keep their original meaning.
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
        return IsFrameworkStamp(s) ? AppFlavor.Framework : AppFlavor.SelfContained;
    }

    public static bool IsFrameworkStamp(string s) =>
        s.Equals(FrameworkToken, StringComparison.OrdinalIgnoreCase)
        || s.Equals(LegacyFrameworkToken, StringComparison.OrdinalIgnoreCase)
        || s.Equals("framework-dependent", StringComparison.OrdinalIgnoreCase);

    public static string ReleaseExeName(AppFlavor flavor) =>
        flavor == AppFlavor.Framework ? FrameworkExe : SelfContainedExe;

    /// <summary>Asset names to look up, preferred first. Self-contained is always only SteamLZXTray.exe.</summary>
    public static IReadOnlyList<string> ReleaseExeNames(AppFlavor flavor, bool acceptLegacyFrameworkAsset = AcceptLegacyFrameworkAsset)
    {
        if (flavor != AppFlavor.Framework) return new[] { SelfContainedExe };
        return acceptLegacyFrameworkAsset
            ? new[] { FrameworkExe, LegacyFrameworkExe }
            : new[] { FrameworkExe };
    }

    /// <summary>First of this flavor's asset names present in <paramref name="availableNames"/>, or null.</summary>
    public static string? PickReleaseExe(AppFlavor flavor, IEnumerable<string> availableNames, bool acceptLegacyFrameworkAsset = AcceptLegacyFrameworkAsset)
    {
        foreach (var want in ReleaseExeNames(flavor, acceptLegacyFrameworkAsset))
            foreach (var have in availableNames)
                if (have.Equals(want, StringComparison.OrdinalIgnoreCase))
                    return want;
        return null;
    }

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
