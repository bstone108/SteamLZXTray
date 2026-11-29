namespace SteamLZXTray;

internal enum RunKind { None, Scheduled, Manual, Triggered }

/// <summary>
/// Pass progress and totals (state.json), saved often so a power cut resumes where it stopped.
/// Property names are the file format; don't rename them. Older files simply lack the newer properties.
/// </summary>
internal sealed class RunState
{
    public RunKind ActiveRun { get; set; } = RunKind.None;
    public DateTime? RunStartedUtc { get; set; }
    public string? CurrentUnitKey { get; set; }
    /// <summary>Relative path (inside the current unit) of the last fully handled file.</summary>
    public string? LastCompletedRelPath { get; set; }
    /// <summary>True if the current unit had in-use files skipped (persisted so a power cut can't lose it).</summary>
    public bool CurrentUnitIncomplete { get; set; }
    public List<string> TriggeredUnitKeys { get; set; } = new();
    public List<string> PendingTriggerKeys { get; set; } = new();
    /// <summary>
    /// Exclusion list Pending flags: checked games waiting for (or mid) decompression.
    /// Checking only adds a Pending (Decompress) entry. Unchecking clears it and queues the game for normal compression (PendingTriggerKeys).
    /// Survives restarts.
    /// </summary>
    public List<PendingGameListItem> PendingGameListActions { get; set; } = new();
    /// <summary>Keys whose Exclusion list decompress job finished successfully (Complete; shown green).</summary>
    public List<string> CompletedDecompressKeys { get; set; } = new();
    /// <summary>Set when a decompress job walked a previously compressed game and unpacked 0 files (title-bar warning).</summary>
    public bool DecompressStuck { get; set; }
    public DateTime? LastScheduledRunUtc { get; set; }
    public DateTime? LastRunCompletedUtc { get; set; }
    /// <summary>
    /// Per-game real figures (key = unit key): files currently WOF-LZX compressed and logical minus size on disk.
    /// The Total shown in the UI is the sum of these, so it cannot drift: it is re-measured whenever a game is
    /// walked (and on full scans), zeroed for excluded or uninstalled games. Replaces the old lifetime counters
    /// (TotalBytesSaved / TotalFilesCompressed), which older files may still contain and are ignored.
    /// </summary>
    public Dictionary<string, GameSavings> GameSavings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Data baseline of the build that last wrote this file. 0 = written by a build older than 2026.11.28.11, whose
    /// detection (hidden WOF tag) made counters, game log, skip list and flags unreliable; see <see cref="ApplyBaselineMigration"/>.
    /// </summary>
    public int DataBaseline { get; set; }
    /// <summary>Start a full scan immediately (set by the baseline migration; cleared when that pass starts).</summary>
    public bool RunFullScanNow { get; set; }
    /// <summary>America/Chicago date (yyyy-MM-dd) of the last completed full scan. Seeded on upgrade.</summary>
    public string? LastFullScanDate { get; set; }
    /// <summary>The current pass is a full scan (persisted so a restart resumes it as one).</summary>
    public bool FullScanActive { get; set; }
    public long RunBytesSaved { get; set; }
    public long RunFilesProcessed { get; set; }
    public long RunFilesCompressed { get; set; }
    /// <summary>True if PassStartSnapshot was taken when this pass began (or when a legacy pass was restarted).</summary>
    public bool HasPassStartSnapshot { get; set; }
    /// <summary>Set when a legacy pass is reset from scratch; this pass does not skip games via the game log.</summary>
    public bool IgnoreGameLogForPass { get; set; }
    /// <summary>Every Steam game's ACF fingerprint at the start of the current pass. Reused on resume; never retaken mid-pass.</summary>
    public Dictionary<string, SteamGameState> PassStartSnapshot { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>True if LastKnownSteamState has been seeded (empty is a valid baseline when you have no games).</summary>
    public bool HasLastKnownSteamState { get; set; }
    /// <summary>Last observed ACF fingerprint of every Steam game, persisted across restarts for startup and rescan compares.</summary>
    public Dictionary<string, SteamGameState> LastKnownSteamState { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static RunState Load(Action<string>? log) => Normalize(AtomicJson.Load(AppPaths.State, () => new RunState(), log));

    /// <summary>Re-wraps dictionaries with case-insensitive keys and replaces nulls left by older or hand-edited files.</summary>
    internal static RunState Normalize(RunState s)
    {
        s.PassStartSnapshot = new Dictionary<string, SteamGameState>(s.PassStartSnapshot ?? new(), StringComparer.OrdinalIgnoreCase);
        s.LastKnownSteamState = new Dictionary<string, SteamGameState>(s.LastKnownSteamState ?? new(), StringComparer.OrdinalIgnoreCase);
        s.GameSavings = new Dictionary<string, GameSavings>(
            (s.GameSavings ?? new()).Where(kv => kv.Value != null && !string.IsNullOrWhiteSpace(kv.Key))
                .ToDictionary(kv => kv.Key, kv => new GameSavings { Files = Math.Max(0, kv.Value.Files), SavedBytes = Math.Max(0, kv.Value.SavedBytes) },
                    StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        s.LastFullScanDate = SavingsMath.MigrateLastFullScanDate(s.LastFullScanDate);
        s.PendingTriggerKeys ??= new();
        s.TriggeredUnitKeys ??= new();
        s.PendingGameListActions = NormalizeGameListActions(s.PendingGameListActions);
        s.CompletedDecompressKeys = AppSettings.NormalizeKeys(s.CompletedDecompressKeys);
        // A key cannot be both Pending and Complete; Pending wins.
        if (s.CompletedDecompressKeys.Count > 0)
        {
            var pending = new HashSet<string>(s.PendingGameListActions.Select(x => x.Key), StringComparer.OrdinalIgnoreCase);
            s.CompletedDecompressKeys.RemoveAll(k => pending.Contains(k));
        }
        return s;
    }

    public const int CurrentDataBaseline = 1;

    /// <summary>
    /// First start on build 2026.11.28.11 or newer, from an older file: reset everything the older detection
    /// (listing tag only, re-SET counted as compressed, DELETE result trusted) may have gotten wrong, then ask for an
    /// immediate full scan. Resets the inflated saved and lifetime counters, the Exclusion list Complete flags and
    /// Stuck warning (every checked game goes back to Pending so it is re-verified with the real WOF query), the
    /// in-progress pass, queued update triggers and the legacy reset flag. It keeps user settings, the checked set,
    /// and LastKnownSteamState. The caller also clears the game log and the skip list when this returns true.
    /// </summary>
    internal bool ApplyBaselineMigration(IEnumerable<string> checkedKeys)
    {
        if (DataBaseline >= CurrentDataBaseline) return false;
        GameSavings.Clear();
        CompletedDecompressKeys.Clear();
        PendingGameListActions.Clear();
        foreach (var k in AppSettings.NormalizeKeys(checkedKeys.ToList()))
            SetPendingDecompress(k);
        DecompressStuck = false;
        IgnoreGameLogForPass = false;
        ActiveRun = RunKind.None;
        RunStartedUtc = null;
        CurrentUnitKey = null;
        LastCompletedRelPath = null;
        CurrentUnitIncomplete = false;
        TriggeredUnitKeys.Clear();
        PendingTriggerKeys.Clear();
        PassStartSnapshot.Clear();
        HasPassStartSnapshot = false;
        RunBytesSaved = 0;
        RunFilesProcessed = 0;
        RunFilesCompressed = 0;
        FullScanActive = false;
        RunFullScanNow = true;
        DataBaseline = CurrentDataBaseline;
        return true;
    }

    /// <summary>
    /// Every checked (excluded) game that is neither Pending nor Complete becomes Pending, appended in the checked
    /// order (FIFO behind anything already queued). Runs at every load: older builds consumed or never recorded the
    /// queue (a state.json from .07 has no Pending/Complete at all), so a game that is checked in settings.json but
    /// absent here would otherwise never be verified. A game already Complete (verified decompression) stays green.
    /// Returns the keys that were added.
    /// </summary>
    internal List<string> EnsurePendingForChecked(IEnumerable<string>? checkedKeys)
    {
        var added = new List<string>();
        if (checkedKeys == null) return added;
        foreach (var k in AppSettings.NormalizeKeys(checkedKeys.ToList()))
        {
            if (IsDecompressPending(k) || IsDecompressComplete(k)) continue;
            SetPendingDecompress(k);
            added.Add(k);
        }
        return added;
    }

    public void Save() => AtomicJson.Save(AppPaths.State, this);

    /// <summary>Total files / saved bytes: the sum of the per-game figures.</summary>
    internal (long Files, long SavedBytes) TotalSavings() => SavingsMath.Total(GameSavings.Values);

    /// <summary>
    /// Whether a game-log completion should show in the Status "Compressed" counts.
    /// During a legacy no-snapshot reset pass (IgnoreGameLogForPass), only completions
    /// after the reset count, so the displayed totals restart at 0. The game log itself is kept.
    /// </summary>
    internal static bool CountsForDisplay(bool ignoreGameLogForPass, DateTime? runStartedUtc, DateTime completedUtc) =>
        !ignoreGameLogForPass || (runStartedUtc != null && completedUtc > runStartedUtc.Value);

    internal static List<PendingGameListItem> NormalizeGameListActions(List<PendingGameListItem>? items)
    {
        var list = new List<PendingGameListItem>();
        if (items == null) return list;
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in items)
        {
            if (raw == null || string.IsNullOrWhiteSpace(raw.Key)) continue;
            // Legacy uncheck used to queue Compress; that is no longer a queued action.
            if (raw.Action != GameListAction.Decompress) continue;
            string key = raw.Key.Trim();
            if (index.TryGetValue(key, out int i))
                list[i].Action = GameListAction.Decompress; // keep the first key's casing
            else
            {
                index[key] = list.Count;
                list.Add(new PendingGameListItem { Key = key, Action = GameListAction.Decompress });
            }
        }
        return list;
    }

    /// <summary>Replace any queued action for this game (last click wins).</summary>
    internal void SetGameListAction(string key, GameListAction action)
    {
        PendingGameListActions.RemoveAll(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        PendingGameListActions.Add(new PendingGameListItem { Key = key, Action = action });
    }

    internal bool RemoveGameListAction(string key)
    {
        int n = PendingGameListActions.RemoveAll(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return n > 0;
    }

    internal List<string> GameListKeys(GameListAction action) =>
        PendingGameListActions.Where(x => x.Action == action).Select(x => x.Key).ToList();

    internal bool HasGameListAction(string key, GameListAction action) =>
        PendingGameListActions.Any(x => x.Action == action && x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    internal bool IsDecompressPending(string key) => HasGameListAction(key, GameListAction.Decompress);

    internal bool IsDecompressComplete(string key) =>
        CompletedDecompressKeys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Checking a game: add Pending, clear Complete for that key.</summary>
    internal void SetPendingDecompress(string key)
    {
        SetGameListAction(key, GameListAction.Decompress);
        CompletedDecompressKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Decompress job finished: clear Pending, set Complete.</summary>
    internal void SetDecompressComplete(string key)
    {
        RemoveGameListAction(key);
        if (!IsDecompressComplete(key))
            CompletedDecompressKeys.Add(key);
    }

    /// <summary>Clear that game's Pending and Complete flags (no queueing).</summary>
    internal void ClearDecompressFlags(string key)
    {
        RemoveGameListAction(key);
        CompletedDecompressKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Unchecking: clear that game's Pending and Complete flags AND queue it for normal compression. The queue is the
    /// persisted trigger queue (the same one Steam updates use): the next triggered pass walks every file of the game
    /// at normal priority under the usual idle limits, ignoring the game log. FIFO behind anything already queued;
    /// a game already queued is not added twice. Returns true if the game was added.
    /// </summary>
    internal bool UncheckAndQueueCompress(string key)
    {
        ClearDecompressFlags(key);
        if (PendingTriggerKeys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) return false;
        PendingTriggerKeys.Add(key);
        return true;
    }
}

/// <summary>Desired Exclusion list state for one game, persisted in state.json until it has been applied.</summary>
internal enum GameListAction { Decompress, Compress }

internal sealed class PendingGameListItem
{
    public string Key { get; set; } = "";
    public GameListAction Action { get; set; }
}

/// <summary>Install-state fingerprint of one Steam game (buildid, LastUpdated, SizeOnDisk, StateFlags), stored in state.json.</summary>
internal sealed class SteamGameState
{
    /// <summary>ACF StateFlags value for a fully installed, not-updating game.</summary>
    public const int FullyInstalled = 4;

    public string Name { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string LastUpdated { get; set; } = "";
    public string SizeOnDisk { get; set; } = "";
    public int StateFlags { get; set; }

    public static SteamGameState FromAcf(AcfInfo a) => new()
    {
        Name = a.Name,
        BuildId = a.BuildId,
        LastUpdated = a.LastUpdated,
        SizeOnDisk = a.SizeOnDisk,
        StateFlags = a.StateFlags,
    };

    public bool SameAs(SteamGameState other) =>
        BuildId == other.BuildId
        && LastUpdated == other.LastUpdated
        && SizeOnDisk == other.SizeOnDisk
        && StateFlags == other.StateFlags;
}
