namespace SteamLZXTray;

/// <summary>
/// One-shot job for data baseline 2 (<see cref="StateMigrations"/>). Compares discovered units to the game log
/// and queues only what was never finished. Shared apps whose folder is already done are marked complete and
/// are not queued. Does not start, reset, or reschedule a pass, and does not read game files.
/// </summary>
internal static class CatchUp
{
    internal sealed class AppCompletion
    {
        public string Key = "";
        public string Name = "";
        public string BuildId = "";
        public string Library = "";
        public AcfInfo? Acf;
    }

    internal sealed class Plan
    {
        public List<string> QueueKeys = new();
        public List<AppCompletion> MarkComplete = new();
    }

    /// <summary>
    /// <paramref name="loggedBuild"/> is the game-log build id for an app key, or null when that app was never finished.
    /// <paramref name="folderDone"/> is for sourcemods and other folder units (no app id).
    /// <paramref name="queueExtraRootsOnDoneInstalls"/> is true for the baseline 2 step: a finished install that
    /// now has workshop content is queued once. Later baselines leave workshop changes to the manifest watcher.
    /// </summary>
    public static Plan Reconcile(
        IReadOnlyList<InstallLayout.Walk> walks,
        Func<string, string?> loggedBuild,
        Func<string, bool> folderDone,
        ICollection<string> alreadyPending,
        bool queueExtraRootsOnDoneInstalls)
    {
        var pending = alreadyPending as HashSet<string> ?? alreadyPending.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = new Plan();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in walks)
        {
            if (w.Apps.Count == 0)
            {
                if (!folderDone(w.Key)) Enqueue(plan, queued, pending, w.Key);
                continue;
            }
            bool installDone = false;
            for (int i = 0; i < w.Apps.Count && i < w.AppKeys.Count; i++)
            {
                string? logged = loggedBuild(w.AppKeys[i]);
                if (logged != null && logged == w.Apps[i].BuildId) installDone = true;
            }
            if (!installDone)
            {
                Enqueue(plan, queued, pending, w.Key);
                continue;
            }
            for (int i = 0; i < w.Apps.Count && i < w.AppKeys.Count; i++)
            {
                var app = w.Apps[i];
                string key = w.AppKeys[i];
                string? logged = loggedBuild(key);
                if (logged != null && logged == app.BuildId) continue;
                plan.MarkComplete.Add(new AppCompletion
                {
                    Key = key,
                    Name = string.IsNullOrEmpty(app.Name) ? app.InstallDir : app.Name,
                    BuildId = app.BuildId,
                    Library = LibraryOf(key),
                    Acf = app,
                });
            }
            if (queueExtraRootsOnDoneInstalls && w.WorkshopRoots.Count > 0)
                Enqueue(plan, queued, pending, w.Key);
        }
        return plan;
    }

    /// <summary>
    /// Write the plan into the pending queue and the game log. Does not touch schedule fields
    /// (last run, active pass, full-scan flags).
    /// </summary>
    public static void ApplyPlan(RunState state, GameLog log, Plan plan)
    {
        foreach (var k in plan.QueueKeys)
        {
            if (state.PendingTriggerKeys.Any(x => x.Equals(k, StringComparison.OrdinalIgnoreCase))) continue;
            state.PendingTriggerKeys.Add(k);
        }
        foreach (var c in plan.MarkComplete)
        {
            if (log.Steam.TryGetValue(c.Key, out var existing) && existing.BuildId == c.BuildId) continue;
            log.Steam[c.Key] = new GameLogEntry
            {
                Name = c.Name,
                BuildId = c.BuildId,
                Library = c.Library,
                CompletedUtc = DateTime.UtcNow,
            };
            if (state.HasLastKnownSteamState && c.Acf != null && !SteamGameState.IsUpdatePending(c.Acf.StateFlags))
                state.LastKnownSteamState[c.Key] = SteamGameState.FromAcf(c.Acf);
        }
    }

    private static void Enqueue(Plan plan, HashSet<string> queued, HashSet<string> pending, string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (pending.Contains(key) || !queued.Add(key)) return;
        plan.QueueKeys.Add(key);
    }

    private static string LibraryOf(string key)
    {
        int i = key.LastIndexOf('|');
        return i > 0 ? key[..i] : "";
    }
}
