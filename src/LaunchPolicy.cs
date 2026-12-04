namespace SteamLZXTray;

internal enum LaunchDecision
{
    /// <summary>This copy is a newer version: hand it over through the update pipeline (or install it when nothing runs).</summary>
    Upgrade,
    /// <summary>Same version and the same flavor: just bring up the existing window.</summary>
    Same,
    /// <summary>Older: never go backwards; bring up the existing window and say so.</summary>
    Older,
    /// <summary>
    /// Same version (or the pending update's version) but the other flavor, launched on purpose: install it the same way
    /// as an upgrade, so a self-contained install can become framework-dependent and the other way around. Never used
    /// when the launched copy's version is lower.
    /// </summary>
    SwitchFlavor,
}

/// <summary>Version and flavor rules for a copy launched by hand (never downgrade; a deliberate same-version flavor switch is allowed).</summary>
internal static class LaunchPolicy
{
    /// <summary>Against a running copy: compare with the higher of its version and the update it is handing off to (and that update's flavor).</summary>
    public static LaunchDecision Decide(Version mine, AppFlavor mineFlavor, Version running, AppFlavor runningFlavor, Version? pending, AppFlavor? pendingFlavor)
    {
        var best = pending != null && pending > running ? pending : running;
        var bestFlavor = pending != null && pending == best ? (pendingFlavor ?? runningFlavor) : runningFlavor;
        return Compare(mine, mineFlavor, best, bestFlavor);
    }

    /// <summary>Against the installed exe (nothing running, or an older running build without the link). Null: not installed.</summary>
    public static LaunchDecision DecideAgainstInstalled(Version mine, AppFlavor mineFlavor, Version? installed, AppFlavor installedFlavor) =>
        installed == null ? LaunchDecision.Upgrade : Compare(mine, mineFlavor, installed, installedFlavor);

    private static LaunchDecision Compare(Version mine, AppFlavor mineFlavor, Version other, AppFlavor otherFlavor)
    {
        if (mine > other) return LaunchDecision.Upgrade;
        if (mine < other) return LaunchDecision.Older;
        return mineFlavor != otherFlavor ? LaunchDecision.SwitchFlavor : LaunchDecision.Same;
    }
}
