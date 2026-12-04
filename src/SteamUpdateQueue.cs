namespace SteamLZXTray;

/// <summary>
/// Detects Steam-manifest changes that should be added to the pending-trigger queue (live watcher hits,
/// the startup ACF scan, and the end-of-pass scan). Detection only queues; it never writes the cached ACF
/// baseline. That cache is updated only after a game is processed through the normal compress path.
/// Live watching stays on whenever the setting is on, including during a pass.
/// </summary>
internal static class SteamUpdateQueue
{
    /// <param name="stateFlags">The ACF StateFlags bitmask. Ready when the FullyInstalled bit is set and Steam is not writing the install.</param>
    /// <param name="knownSame">True when last-known state already matches this ACF (no change).</param>
    /// <param name="hasLastKnownBaseline">True when last-known Steam state has been seeded.</param>
    /// <param name="gameLogBuildMatches">
    /// Used only when there is no last-known baseline: true if the game log already has this buildid
    /// (legacy watcher behavior, so the first run does not queue every installed game).
    /// </param>
    /// <param name="excluded">True if this game is on the Exclusion list.</param>
    /// <param name="alreadyPending">True if the game is already on the pending-trigger queue.</param>
    /// <param name="workshop">Workshop fingerprint, or <see cref="SteamGameState.WorkshopBusy"/> while it is downloading.</param>
    /// <param name="stagingSize">ACF StagingSize. Non-zero means Steam is still committing.</param>
    /// <param name="buildId">Installed buildid.</param>
    /// <param name="targetBuildId">ACF TargetBuildID. A different non-zero value means the new build is not committed yet.</param>
    public static bool ShouldQueue(
        int stateFlags,
        bool knownSame,
        bool hasLastKnownBaseline,
        bool gameLogBuildMatches,
        bool excluded,
        bool alreadyPending,
        string? workshop = null,
        long stagingSize = 0,
        string? buildId = null,
        string? targetBuildId = null)
    {
        return SteamGameState.IsFullyInstalled(stateFlags, stagingSize, buildId, targetBuildId)
            && !SteamGameState.IsWorkshopBusy(workshop)
            && !knownSame
            && !(!hasLastKnownBaseline && gameLogBuildMatches)
            && !excluded
            && !alreadyPending;
    }

    /// <summary>
    /// A queued key is walked only when its manifest is settled. A custom folder, or a Steam key whose manifest
    /// is gone, is not held. Mid-update games stay on the queue.
    /// </summary>
    public static bool ShouldStartTriggered(string key, SteamGameState? state)
    {
        if (!AppSettings.IsSteamExclusionKey(key)) return true;
        if (state == null) return true;
        return SteamGameState.IsFullyInstalled(state);
    }

    public sealed record Detection(string Key, SteamGameState State, string Why);

    /// <summary>
    /// Fully installed games that are new or changed versus the pass-start snapshot (when given) or the
    /// cached last-known state (when given). The snapshot and cache are read-only: this method does not write them.
    /// </summary>
    public static List<Detection> DetectChanges(
        Dictionary<string, SteamGameState> current,
        Dictionary<string, SteamGameState>? passSnapshot,
        Dictionary<string, SteamGameState>? lastKnown,
        Func<string, bool> excluded,
        ICollection<string> alreadyPending)
    {
        var pending = alreadyPending as HashSet<string> ?? alreadyPending.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<Detection>();
        foreach (var (key, now) in current)
        {
            if (!SteamGameState.IsFullyInstalled(now)) continue; // still updating; the watcher will queue when it finishes
            if (SteamGameState.IsWorkshopBusy(now.Workshop)) continue;
            string? why = null;
            if (passSnapshot != null)
            {
                if (!passSnapshot.TryGetValue(key, out var snap)) why = "installed during the pass";
                else if (!snap.SameAs(now)) why = "changed during the pass";
            }
            if (why == null && lastKnown != null)
            {
                if (!lastKnown.TryGetValue(key, out var prev)) why = "new";
                else if (!prev.SameAs(now)) why = "changed since last known state";
            }
            if (why == null) continue;
            if (excluded(key)) continue;
            if (pending.Contains(key)) continue;
            found.Add(new Detection(key, now, why));
        }
        return found;
    }

    /// <summary>True when two cached ACF baselines have the same keys and fingerprints (and names).</summary>
    public static bool SameCache(Dictionary<string, SteamGameState> a, Dictionary<string, SteamGameState> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, left) in a)
        {
            if (!b.TryGetValue(key, out var right)) return false;
            if (!left.SameAs(right) || left.Name != right.Name) return false;
        }
        return true;
    }

    public static Dictionary<string, SteamGameState> CloneCache(Dictionary<string, SteamGameState> cache) =>
        new(cache, StringComparer.OrdinalIgnoreCase);

    /// <summary>Record one game's ACF fingerprint after it was processed through the normal compress path.</summary>
    public static void RecordProcessed(Dictionary<string, SteamGameState> cache, string key, SteamGameState now) =>
        cache[key] = now;
}
