namespace SteamLZXTray;

/// <summary>
/// Whether a live Steam-manifest watcher hit should be added to the pending-trigger queue.
/// Live watching stays on whenever the setting is on, including during a pass: a pass being in progress is not a
/// reason to ignore the hit. The end-of-pass full ACF scan still runs as a backup.
/// </summary>
internal static class SteamUpdateQueue
{
    /// <param name="stateFlags">The ACF StateFlags value (4 = fully installed).</param>
    /// <param name="knownSame">True when last-known state already matches this ACF (no change).</param>
    /// <param name="hasLastKnownBaseline">True when last-known Steam state has been seeded.</param>
    /// <param name="gameLogBuildMatches">
    /// Used only when there is no last-known baseline: true if the game log already has this buildid
    /// (legacy watcher behavior, so the first run does not queue every installed game).
    /// </param>
    /// <param name="excluded">True if this game is on the Exclusion list.</param>
    /// <param name="alreadyPending">True if the game is already on the pending-trigger queue.</param>
    public static bool ShouldQueue(
        int stateFlags,
        bool knownSame,
        bool hasLastKnownBaseline,
        bool gameLogBuildMatches,
        bool excluded,
        bool alreadyPending)
    {
        return stateFlags == SteamGameState.FullyInstalled
            && !knownSame
            && !(!hasLastKnownBaseline && gameLogBuildMatches)
            && !excluded
            && !alreadyPending;
    }
}
