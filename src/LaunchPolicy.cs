namespace SteamLZXTray;

internal enum LaunchDecision
{
    /// <summary>This copy is newer: hand it over through the update pipeline (or install it when nothing runs).</summary>
    Upgrade,
    /// <summary>Same version: just bring up the existing window.</summary>
    Same,
    /// <summary>Older: never go backwards; bring up the existing window and say so.</summary>
    Older,
}

/// <summary>Version rules for a copy launched by hand (never downgrade; the highest version wins).</summary>
internal static class LaunchPolicy
{
    /// <summary>Against a running copy: compare with the higher of its version and the update it is handing off to.</summary>
    public static LaunchDecision Decide(Version mine, Version running, Version? pending)
    {
        var best = pending != null && pending > running ? pending : running;
        return Compare(mine, best);
    }

    /// <summary>Against the installed exe (nothing running, or an older running build without the link). Null: not installed.</summary>
    public static LaunchDecision DecideAgainstInstalled(Version mine, Version? installed) =>
        installed == null ? LaunchDecision.Upgrade : Compare(mine, installed);

    private static LaunchDecision Compare(Version mine, Version other) =>
        mine > other ? LaunchDecision.Upgrade : mine == other ? LaunchDecision.Same : LaunchDecision.Older;
}
