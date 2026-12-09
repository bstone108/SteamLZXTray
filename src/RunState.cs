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
    /// <summary>Set when a decompress job found files that report WOF but could not unpack any of them (title-bar warning).</summary>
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
    /// detection (hidden WOF tag) made counters, game log, skip list and flags unreliable; see <see cref="StateMigrations"/>.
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
    /// <summary>True once <see cref="WorkshopBaseline"/> has been seeded from the current workshop manifests. Seeding queues nothing.</summary>
    public bool HasWorkshopBaseline { get; set; }
    /// <summary>Settled workshop manifests per Steam app key (library|appid). Item id to manifest id. Not part of the game fingerprint.</summary>
    public Dictionary<string, WorkshopQueue.ItemSet> WorkshopBaseline { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Workshop items waiting for their own walk (library|appid|itemid). Never a game key.</summary>
    public List<string> PendingWorkshopKeys { get; set; } = new();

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
        s.PendingWorkshopKeys ??= new();
        s.WorkshopBaseline = NormalizeWorkshop(s.WorkshopBaseline);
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

    private static Dictionary<string, WorkshopQueue.ItemSet> NormalizeWorkshop(Dictionary<string, WorkshopQueue.ItemSet>? baseline)
    {
        var clean = new Dictionary<string, WorkshopQueue.ItemSet>(StringComparer.OrdinalIgnoreCase);
        if (baseline == null) return clean;
        foreach (var (key, set) in baseline)
        {
            if (string.IsNullOrWhiteSpace(key) || set == null) continue;
            var items = new Dictionary<string, string>(StringComparer.Ordinal);
            if (set.Items != null)
            {
                foreach (var (id, manifest) in set.Items)
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(manifest))
                        items[id] = manifest;
            }
            set.Items = items;
            clean[key] = set;
        }
        return clean;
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
    /// <summary>Steam EAppState.FullyInstalled. Other bits may be set at the same time.</summary>
    public const int FullyInstalled = 4;
    /// <summary>Update is available; the files already on disk are a finished install.</summary>
    public const int UpdateRequired = 2;
    /// <summary>Steam EAppState.SharedOnly. Half-Life 2 episodes use 4+64 because they share the Half-Life 2 depots. Not "app running" (that bit is 8192).</summary>
    public const int SharedOnly = 64;
    public const int FilesMissing = 32;
    public const int FilesCorrupt = 128;
    public const int UpdateRunning = 256;
    public const int UpdatePaused = 512;
    public const int UpdateStarted = 1024;
    public const int Uninstalling = 2048;
    public const int BackupRunning = 4096;
    /// <summary>Steam EAppState.AppRunning. The install is in place; the game is open.</summary>
    public const int AppRunning = 8192;
    /// <summary>Steam EAppState.DataLocked. Not an update, and not "not installed".</summary>
    public const int Locked = 16;
    public const int Reconfiguring = 65536;
    public const int Validating = 131072;
    public const int AddingFiles = 262144;
    public const int Preallocating = 524288;
    public const int Downloading = 1048576;
    public const int Staging = 2097152;
    public const int Committing = 4194304;
    public const int UpdateStopping = 8388608;
    public const int Uninstalled = 1;

    /// <summary>Bits that mean the install is incomplete or Steam is writing it. FullyInstalled alone is not enough while any of these are set.</summary>
    public const int NotReady =
        Uninstalled | FilesMissing | FilesCorrupt | UpdateRunning | UpdatePaused | UpdateStarted
        | Uninstalling | BackupRunning | Reconfiguring | Validating | AddingFiles | Preallocating
        | Downloading | Staging | Committing | UpdateStopping;

    /// <summary>
    /// The app is gone or the files are not there. An ACF that is still on disk with one of these bits
    /// is not a game to keep counting. Live update bits are not in this mask: Steam often clears
    /// FullyInstalled while it is updating an install that is still on disk.
    /// </summary>
    public const int NotInstalled = Uninstalled | FilesMissing | FilesCorrupt | Uninstalling;

    /// <summary>
    /// Live EAppState bits that mean an update or download is active (Open Steamworks AppsCommon.h).
    /// UpdateRunning (256), UpdatePaused (512), UpdateStarted (1024), Validating (131072),
    /// AddingFiles (262144), Preallocating (524288), Downloading (1048576), Staging (2097152),
    /// Committing (4194304), UpdateStopping (8388608).
    /// UpdateRequired (2) is not a live bit: Steam sets it while an update is queued and the files
    /// on disk are still the previous build (flags 6 is UpdateRequired | FullyInstalled). It is pending
    /// through <see cref="IsUpdatePending"/>, not through this mask. Locked (16) is DataLocked, not an
    /// update. Halo's 1042 is UpdateRequired | Locked | UpdateStarted, so UpdateStarted makes it updating.
    /// UpdatePaused is included: a paused update is not finished, and Steam writes again when it resumes.
    /// AddingFiles, Preallocating and UpdateStopping are the rest of that same pipeline.
    /// </summary>
    public const int Updating =
        UpdateRunning | UpdatePaused | UpdateStarted | Validating | AddingFiles | Preallocating
        | Downloading | Staging | Committing | UpdateStopping;

    public string Name { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string LastUpdated { get; set; } = "";
    public string SizeOnDisk { get; set; } = "";
    public int StateFlags { get; set; }

    /// <summary>
    /// FullyInstalled is set, and none of the <see cref="NotReady"/> bits are set. SharedOnly and AppRunning still count.
    /// UpdateRequired does not clear this: flags 6 stays in the game total and on the Exclusion list.
    /// StagingSize, TargetBuildID and the Bytes* fields are not consulted. Readiness to compress is <see cref="IsReadyToCompress"/>.
    /// </summary>
    public static bool IsFullyInstalled(int stateFlags) =>
        (stateFlags & FullyInstalled) != 0 && (stateFlags & NotReady) == 0;

    public static bool IsFullyInstalled(AcfInfo manifest) =>
        manifest != null && IsFullyInstalled(manifest.StateFlags);

    public static bool IsFullyInstalled(SteamGameState state) =>
        state != null && IsFullyInstalled(state.StateFlags);

    /// <summary>
    /// True when a live update/download bit is set. Discovery keeps the app in the total while the bit is set.
    /// A queued update (UpdateRequired only, flags 6) is not live; <see cref="IsUpdatePending"/> covers both.
    /// </summary>
    public static bool IsUpdating(int stateFlags) => (stateFlags & Updating) != 0;

    /// <summary>
    /// Steam is going to write this install, or already is. UpdateRequired (2) means the update is queued
    /// and the files on disk are still the previous build. The live bits are <see cref="Updating"/>.
    /// StagingSize, TargetBuildID, Bytes* and UpdateResult are not consulted.
    /// </summary>
    public static bool IsUpdatePending(int stateFlags) =>
        (stateFlags & (UpdateRequired | Updating)) != 0;

    /// <summary>
    /// Safe to compress: the install is on disk and Steam has neither queued nor started an update.
    /// Flags 6 (UpdateRequired | FullyInstalled) is installed and counted, and is not ready.
    /// </summary>
    public static bool IsReadyToCompress(int stateFlags) =>
        IsFullyInstalled(stateFlags) && !IsUpdatePending(stateFlags);

    public static bool IsReadyToCompress(AcfInfo? manifest) =>
        manifest != null && IsReadyToCompress(manifest.StateFlags);

    public static bool IsReadyToCompress(SteamGameState? state) =>
        state != null && IsReadyToCompress(state.StateFlags);

    /// <summary>
    /// Belongs in discovery, the game total and the Exclusion list. A finished install uses
    /// <see cref="IsFullyInstalled"/>, so a queued update (flags 6) stays listed. A live update whose
    /// files are still on disk counts too: Steam clears the FullyInstalled bit while it is updating
    /// (Halo shows 1042, UpdateRequired | Locked | UpdateStarted). That does not make the app ready to compress.
    /// </summary>
    public static bool IsCounted(int stateFlags) =>
        IsFullyInstalled(stateFlags) || (IsUpdating(stateFlags) && (stateFlags & NotInstalled) == 0);

    public static bool IsCounted(AcfInfo manifest) =>
        manifest != null && IsCounted(manifest.StateFlags);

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

    /// <summary>
    /// Same install for queueing. UpdateRequired may differ: Steam sets that bit while an update is queued
    /// and clears it again when the update is cancelled, without changing the build. Buildid, LastUpdated
    /// and SizeOnDisk still have to match. Workshop manifests are not part of this fingerprint.
    /// <see cref="SameAs"/> keeps the exact flags for the cache.
    /// </summary>
    public bool SameInstall(SteamGameState other) =>
        other != null
        && BuildId == other.BuildId
        && LastUpdated == other.LastUpdated
        && SizeOnDisk == other.SizeOnDisk
        && (StateFlags & ~UpdateRequired) == (other.StateFlags & ~UpdateRequired);
}
