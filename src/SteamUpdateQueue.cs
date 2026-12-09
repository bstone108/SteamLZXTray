namespace SteamLZXTray;

/// <summary>
/// Detects Steam-manifest changes that should be added to the pending-trigger queue (live watcher hits,
/// the startup ACF scan, and the end-of-pass scan). Detection only queues; it never writes the cached ACF
/// baseline. That cache is updated only after a game is processed through the normal compress path, and a
/// pending update is never stored as that baseline. Live watching stays on whenever the setting is on,
/// including during a pass.
/// </summary>
internal static class SteamUpdateQueue
{
    /// <summary>What to do with one key already on the pending-trigger queue.</summary>
    public enum TriggerDecision
    {
        /// <summary>Manifest is ready and the install changed. Walk it.</summary>
        Start,
        /// <summary>Update is queued or running. Leave the key queued.</summary>
        Hold,
        /// <summary>Settled back to the same build. The key was the UpdateRequired bit; do not walk.</summary>
        Drop,
    }

    /// <summary>
    /// One pass over the pending-trigger queue. Ready keys are walked and stay queued until that walk finishes.
    /// Hold keys stay. Drop keys settled back to the same build and are removed. Kept is the queue after this pass
    /// (ready and hold, in the original order). Excluded keys are in none of the lists.
    /// </summary>
    public readonly record struct TriggerPartition(List<string> Ready, List<string> Hold, List<string> Drop, List<string> Kept);

    /// <summary>Result of re-reading a unit's manifests immediately before it walks.</summary>
    public readonly record struct WalkGate(bool Walk, bool Requeue);

    /// <param name="stateFlags">The ACF StateFlags bitmask. Ready when the install is on disk and no update is queued or running.</param>
    /// <param name="knownSame">True when last-known state already matches this install (UpdateRequired alone is not a change).</param>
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
        return SteamGameState.IsReadyToCompress(stateFlags)
            && !knownSame
            && !(!hasLastKnownBaseline && gameLogBuildMatches)
            && !excluded
            && !alreadyPending;
    }

    /// <summary>
    /// A queued key is walked when its manifest is ready to compress. A custom folder, or a Steam key whose
    /// manifest is gone, is not held. A queued or live update stays on the queue. Stale StagingSize,
    /// TargetBuildID and Bytes* values do not hold it.
    /// </summary>
    public static bool ShouldStartTriggered(string key, SteamGameState? state)
    {
        if (!AppSettings.IsSteamExclusionKey(key)) return true;
        if (state == null) return true;
        return SteamGameState.IsReadyToCompress(state);
    }

    /// <summary>
    /// Readiness, then the baseline. A pending manifest waits. A manifest that settled to the same build
    /// (flags 6 back to 4, buildid unchanged) is dropped so a key queued by that bit is not walked.
    /// A new buildid starts. <paramref name="lastKnown"/> null means there is no baseline to compare.
    /// </summary>
    public static TriggerDecision DecideTriggered(string key, SteamGameState? now, SteamGameState? lastKnown)
    {
        if (!ShouldStartTriggered(key, now)) return TriggerDecision.Hold;
        if (lastKnown != null && now != null && lastKnown.SameInstall(now)) return TriggerDecision.Drop;
        return TriggerDecision.Start;
    }

    /// <summary>
    /// Sort <paramref name="pending"/> into start, hold and drop, and the keys that stay queued.
    /// A start key stays until the walk finishes. A hold key stays. A drop or excluded key leaves.
    /// When <paramref name="snap"/> is null the manifests could not be read: nothing starts and nothing is dropped.
    /// <paramref name="lastKnown"/> null means there is no baseline yet.
    /// </summary>
    public static TriggerPartition PartitionTriggered(
        IReadOnlyList<string> pending,
        Dictionary<string, SteamGameState>? snap,
        Dictionary<string, SteamGameState>? lastKnown,
        Func<string, bool> excluded)
    {
        var ready = new List<string>();
        var hold = new List<string>();
        var drop = new List<string>();
        var kept = new List<string>();
        foreach (var key in pending)
        {
            if (excluded(key)) continue;
            if (snap == null)
            {
                hold.Add(key);
                kept.Add(key);
                continue;
            }
            SteamGameState? state = null;
            snap.TryGetValue(key, out state);
            SteamGameState? known = null;
            if (lastKnown != null)
                lastKnown.TryGetValue(key, out known);
            switch (DecideTriggered(key, state, known))
            {
                case TriggerDecision.Start:
                    ready.Add(key);
                    kept.Add(key);
                    break;
                case TriggerDecision.Hold:
                    hold.Add(key);
                    kept.Add(key);
                    break;
                case TriggerDecision.Drop:
                    drop.Add(key);
                    break;
            }
        }
        return new TriggerPartition(ready, hold, drop, kept);
    }

    /// <summary>
    /// Fresh StateFlags read from each app's ACF immediately before that unit walks. An empty list means
    /// there was nothing to read (a custom folder, or the file could not be read) and the walk proceeds.
    /// Pending skips the walk and keeps the key queued. A manifest that is not installed is skipped and not queued.
    /// </summary>
    public static WalkGate GateWalk(IReadOnlyList<int> freshFlags)
    {
        if (freshFlags.Count == 0) return new WalkGate(true, false);
        foreach (var flags in freshFlags)
            if (SteamGameState.IsUpdatePending(flags)) return new WalkGate(false, true);
        foreach (var flags in freshFlags)
            if (SteamGameState.IsReadyToCompress(flags)) return new WalkGate(true, false);
        return new WalkGate(false, false);
    }

    /// <summary>Add <paramref name="key"/> to the pending-trigger queue if it is not already there. Returns true when it was added.</summary>
    public static bool LeaveQueued(IList<string> pending, string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (pending.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) return false;
        pending.Add(key);
        return true;
    }

    /// <summary>Remove <paramref name="key"/> from the pending-trigger queue. Returns true when an entry was removed.</summary>
    public static bool RemoveQueued(IList<string> pending, string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        bool removed = false;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            if (!pending[i].Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            pending.RemoveAt(i);
            removed = true;
        }
        return removed;
    }

    /// <summary>
    /// Scheduled, manual and full-scan passes walk a unit when it has no manifest (a custom folder) or any
    /// app is ready to compress. A queued or in-progress update stays out of that pass. A triggered run does
    /// not use this: its keys stay in order so a resume cursor still lands, and <see cref="GateWalk"/> skips
    /// one that is pending.
    /// </summary>
    public static bool IncludeInPass(IReadOnlyList<AcfInfo> apps) =>
        apps.Count == 0 || apps.Any(SteamGameState.IsReadyToCompress);

    public sealed record Detection(string Key, SteamGameState State, string Why);

    /// <summary>
    /// Ready-to-compress games that are new or changed versus the pass-start snapshot (when given) or the
    /// cached last-known state (when given). The snapshot and cache are read-only: this method does not write them.
    /// A transition that only sets or clears UpdateRequired is not a change, so flags 4 to 6 does not queue and
    /// flags 6 back to 4 with the same buildid does not queue either. A new buildid does.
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
            if (!SteamGameState.IsReadyToCompress(now)) continue; // queued or running; the watcher queues it when it settles
            string? why = null;
            if (passSnapshot != null)
            {
                if (!passSnapshot.TryGetValue(key, out var snap)) why = "installed during the pass";
                else if (!snap.SameInstall(now)) why = "changed during the pass";
            }
            if (why == null && lastKnown != null)
            {
                if (!lastKnown.TryGetValue(key, out var prev)) why = "new";
                else if (!prev.SameInstall(now)) why = "changed since last known state";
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

    /// <summary>
    /// First-run baseline. Pending manifests are left out, so a queued update is not stored as the settled install.
    /// When that game becomes ready it is seen as new and queued once.
    /// </summary>
    public static Dictionary<string, SteamGameState> BaselineWithoutPending(Dictionary<string, SteamGameState> current)
    {
        var kept = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, state) in current)
            if (!SteamGameState.IsUpdatePending(state.StateFlags)) kept[key] = state;
        return kept;
    }

    /// <summary>
    /// Record one game's ACF fingerprint after it was processed through the normal compress path.
    /// A pending state is refused, so the previous baseline stays until the install settles.
    /// </summary>
    public static bool RecordProcessed(Dictionary<string, SteamGameState> cache, string key, SteamGameState now)
    {
        if (SteamGameState.IsUpdatePending(now.StateFlags)) return false;
        cache[key] = now;
        return true;
    }
}
