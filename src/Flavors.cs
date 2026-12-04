namespace SteamLZXTray;

/// <summary>
/// How a release is packaged: the withframework (self-contained) exe bundles the .NET 8 runtime; the noframework exe
/// is smaller and needs the installed .NET 8 Desktop Runtime. Embedded in each exe at build time (<see cref="AppInfo.Flavor"/>).
/// An exe with no flavor stamp (builds through 2026.11.28.20) is treated as withframework / self-contained.
/// The noframework flavor was labeled "framework" in 2026.12.03.01–.04; both stamps are the same flavor.
/// The withframework flavor was labeled "selfcontained" through 2026.12.03.06; both stamps are the same flavor.
/// SteamLZXTray.exe on a release is the native installer, not an app flavor; installed and staged copies still use that
/// name at the install path. App updaters look up their own flavor's asset (and its aliases) and only fall back to the
/// installer when no newer release has that flavor's file.
/// </summary>
internal enum AppFlavor
{
    SelfContained,
    Framework,
}

/// <summary>Parse/format for the flavor stamp and the GitHub release asset names that go with each flavor.</summary>
internal static class Flavors
{
    /// <summary>Stamp written by this build for the self-contained flavor.</summary>
    public const string SelfContainedToken = "withframework";
    /// <summary>Stamp written through 2026.12.03.06; parsed as the same flavor as <see cref="SelfContainedToken"/>.</summary>
    public const string LegacySelfContainedToken = "selfcontained";
    /// <summary>Stamp written by this build for the smaller, runtime-dependent flavor.</summary>
    public const string FrameworkToken = "noframework";
    /// <summary>Stamp written by 2026.12.03.01–.04; parsed as the same flavor as <see cref="FrameworkToken"/>.</summary>
    public const string LegacyFrameworkToken = "framework";

    /// <summary>The withframework (self-contained) release exe. This is the default update target for that flavor.</summary>
    public const string WithFrameworkExe = "SteamLZXTray-withframework.exe";
    /// <summary>
    /// The native installer published on every release, and the name used at the install and staging path.
    /// Not a flavor asset: app updaters must not treat it as withframework. Older self-contained builds (through
    /// 2026.12.03.06) still look this name up as their update, which is how they reach the installer.
    /// </summary>
    public const string InstallerExe = "SteamLZXTray.exe";
    /// <summary>The name used at the install and staging path (always <see cref="InstallerExe"/>).</summary>
    public const string SelfContainedExe = InstallerExe;
    /// <summary>The noframework release exe (needs the .NET 8 Desktop Runtime). Default update target for that flavor.</summary>
    public const string FrameworkExe = "SteamLZXTray-noframework.exe";
    /// <summary>
    /// Asset name used by 2026.12.03.01–.04; accepted as an alias of <see cref="FrameworkExe"/>. Those builds look
    /// this name up on /releases/latest only, so every release still publishes it as a byte-identical copy of the
    /// noframework exe.
    /// </summary>
    public const string LegacyFrameworkExe = "SteamLZXTray-framework.exe";

    /// <summary>
    /// Exe assets published on every release: the installer (for old self-contained /latest lookups and for people who
    /// do not know which flavor they need), both current flavor names, and the legacy noframework name.
    /// </summary>
    public static IReadOnlyList<string> EveryReleaseExes { get; } = new[]
    {
        InstallerExe, WithFrameworkExe, FrameworkExe, LegacyFrameworkExe,
    };

    public static string Format(AppFlavor flavor) => flavor == AppFlavor.Framework ? FrameworkToken : SelfContainedToken;

    /// <summary>
    /// Reads a flavor stamp such as "withframework", "selfcontained", "noframework", "framework",
    /// or "flavor=withframework" (the exe Comments field). "selfcontained" is an alias of withframework;
    /// "framework" and "framework-dependent" are aliases of noframework, so older copies and this one treat
    /// each other as the same flavor. Missing or unrecognized values are withframework / self-contained,
    /// so pre-flavor builds keep their original meaning.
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

    public static bool IsSelfContainedStamp(string s) =>
        s.Equals(SelfContainedToken, StringComparison.OrdinalIgnoreCase)
        || s.Equals(LegacySelfContainedToken, StringComparison.OrdinalIgnoreCase);

    public static bool IsInstallerAsset(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Equals(InstallerExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>The preferred (current) release exe name for this flavor. Never the installer.</summary>
    public static string ReleaseExeName(AppFlavor flavor) =>
        flavor == AppFlavor.Framework ? FrameworkExe : WithFrameworkExe;

    /// <summary>Asset names to look up for this flavor, preferred first, then legacy aliases. Does not include the installer.</summary>
    public static IReadOnlyList<string> ReleaseExeNames(AppFlavor flavor) =>
        flavor == AppFlavor.Framework
            ? new[] { FrameworkExe, LegacyFrameworkExe }
            : new[] { WithFrameworkExe };

    /// <summary>First of this flavor's asset names present in <paramref name="availableNames"/>, or null. Never returns the installer.</summary>
    public static string? PickReleaseExe(AppFlavor flavor, IEnumerable<string> availableNames)
    {
        foreach (var want in ReleaseExeNames(flavor))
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
    public static string LocalSums(string hash) => hash.ToLowerInvariant() + "  " + InstallerExe + "\n";

    /// <summary>True if <paramref name="offer"/> should replace <paramref name="current"/> (higher version, or same version and the other flavor).</summary>
    public static bool Prefer(Version offer, AppFlavor offerFlavor, Version current, AppFlavor currentFlavor) =>
        offer > current || (offer == current && offerFlavor != currentFlavor);
}
