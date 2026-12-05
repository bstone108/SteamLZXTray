namespace SteamLZXTray;

/// <summary>
/// Background compression engine. One worker thread runs passes (scheduled, Steam-update-triggered or Run Now),
/// gated per file by <see cref="IdleMonitor"/>. All mutable run state lives in <see cref="RunState"/> and is
/// guarded by <c>_lock</c>.
/// </summary>
/// <remarks>
/// The class is split across files:
/// Engine.cs (state, public API, status), Engine.Steam.cs (library discovery, ACF watchers and scans),
/// Engine.Run.cs (worker loop, schedule, pass lifecycle, completion tracking) and Engine.Walk.cs (file walking,
/// compression and idle waits).
/// </remarks>
internal sealed partial class Engine : IDisposable
{
    private readonly object _lock = new();
    private readonly RunState _state;
    private readonly GameLog _gameLog;
    private readonly SkipList _skip = new();
    private readonly IdleMonitor _monitor = new();
    private readonly Thread _worker;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _stop, _paused, _manualRequested;
    private AppSettings _settings;
    private List<LibraryInfo> _libraries = new();

    // Live status shown in the UI (guarded by _lock).
    private Phase _phase = Phase.Idle;
    private string _waitReason = "", _curLib = "", _curGame = "", _curFile = "", _curVolume = "";

    public event Action? LibrariesChanged;

    /// <summary>
    /// Exclusion-list Pending/Complete changed, or the decompress-stuck flag was saved.
    /// The open list repaints from <see cref="GetGameListItems"/>. This is not a library rescan.
    /// Raised on the worker or the UI thread; handlers must not call back into the engine synchronously.
    /// </summary>
    public event Action? GameListChanged;

    public Engine(AppSettings settings)
    {
        _settings = settings;
        _state = RunState.Load(Log.Write);
        _gameLog = GameLog.Load(Log.Write);
        _skip.Load(Log.Write);
        ApplyMigrations(settings);
        EnqueueCheckedAtLoad(settings);
        _monitor.TreatFullscreenAsGame = settings.TreatFullscreenAsGame;
        _debounceTimer = new System.Threading.Timer(_ => RunGuarded("Steam manifest check", ProcessDebouncedManifests),
            null, Timeout.Infinite, Timeout.Infinite);
        LogResumeState();
        _worker = new Thread(WorkerMain) { IsBackground = true, Name = "LZXWorker" };
    }

    /// <summary>Runs the version-gated migrations (<see cref="StateMigrations"/>) and applies the file resets they ask for.</summary>
    private void ApplyMigrations(AppSettings settings)
    {
        int oldCompleted = _state.CompletedDecompressKeys.Count;
        int oldLog = _gameLog.Steam.Count + _gameLog.Folders.Count, oldSkip = _skip.Count;
        var effects = StateMigrations.Apply(_state, settings.ExcludedGames);
        if (!effects.Applied) return;
        if (effects.ResetGameLog)
        {
            _gameLog.Steam.Clear();
            _gameLog.Folders.Clear();
            _gameLog.Save();
        }
        if (effects.ResetSkipList) _skip.Clear();
        if (effects.CatchUp)
        {
            var (queued, marked) = RunContentCatchUp();
            Log.Write($"Data baseline {StateMigrations.Current}: catch-up queued {queued} unfinished install(s) and marked {marked} shared app(s) complete. No full scan; the schedule was not changed.");
        }
        _state.Save();
        if (effects.ResetGameLog)
            Log.Write($"Upgrade to the 2026.11.28.11 baseline: reset the saved/lifetime counters, {oldLog:N0} game-log completion record(s), {oldSkip:N0} skip-list entr(ies), {oldCompleted} Exclusion list Complete flag(s), any in-progress pass and the legacy reset flag. "
                      + $"All {_state.PendingGameListActions.Count} checked Exclusion list game(s) are Pending again (re-verified with the real WOF query). Settings and the checked set are unchanged. A full scan starts now.");
    }

    /// <summary>
    /// Baseline 2 job. Reads manifests and folder names against the game log. Queues leftovers onto the pending
    /// queue and writes completion records for apps that share an already-finished folder. Does not change
    /// schedule fields.
    /// </summary>
    private (int Queued, int Marked) RunContentCatchUp()
    {
        var walks = new List<InstallLayout.Walk>();
        foreach (var lib in LibraryDiscovery.Discover(Settings).Where(l => l.Kind == LibraryKind.Steam && l.Supported))
            walks.AddRange(LibraryDiscovery.WalksFor(lib));
        var plan = CatchUp.Reconcile(
            walks,
            key => _gameLog.Steam.TryGetValue(key, out var e) ? e.BuildId : null,
            _gameLog.Folders.ContainsKey,
            _state.PendingTriggerKeys,
            queueExtraRootsOnDoneInstalls: true);
        int before = _state.PendingTriggerKeys.Count;
        CatchUp.ApplyPlan(_state, _gameLog, plan);
        if (plan.MarkComplete.Count > 0) _gameLog.Save();
        return (_state.PendingTriggerKeys.Count - before, plan.MarkComplete.Count);
    }

    /// <summary>
    /// Every item already checked on the Exclusion list starts Pending on load (red row, front of the queue, FIFO,
    /// preempts a running pass) unless it is already Complete. The queue used to be fed only by checkbox clicks and
    /// by new keys appearing in settings.json, so a game checked under an older build was never enqueued.
    /// </summary>
    private void EnqueueCheckedAtLoad(AppSettings settings)
    {
        var added = _state.EnsurePendingForChecked(settings.ExcludedGames);
        if (added.Count == 0) return;
        _state.Save();
        Log.Write($"Exclusion list: {added.Count} game(s) already checked at load are Pending decompress (verified with the real WOF query, ahead of compression): {string.Join(", ", added)}");
    }

    private void LogResumeState()
    {
        if (_state.ActiveRun == RunKind.None)
        {
            if (_state.PendingGameListActions.Count > 0)
                Log.Write($"Resuming {_state.PendingGameListActions.Count} pending Exclusion list decompress job(s) from the previous session.");
            return;
        }
        string queued = _state.PendingTriggerKeys.Count > 0 ? $"; {_state.PendingTriggerKeys.Count} Steam update(s) queued" : "";
        if (_state.PendingGameListActions.Count > 0)
            queued += $"; {_state.PendingGameListActions.Count} pending Exclusion list decompress job(s)";
        if (!_state.HasPassStartSnapshot)
            Log.Write($"Pass in progress ({_state.ActiveRun}) found in state with no start snapshot; it will be reset from scratch with a fresh snapshot{queued}.");
        else
            Log.Write($"Pass in progress ({_state.ActiveRun}) found in state; resuming immediately at '{_state.CurrentUnitKey}' after '{_state.LastCompletedRelPath}'{queued}" +
                      $"; reusing start snapshot of {_state.PassStartSnapshot.Count} game(s).");
    }

    public void Start()
    {
        ThreadPool.QueueUserWorkItem(_ => RefreshLibraries());
        _workerStarted = true;
        _worker.Start();
    }

    // ------------------------------------------------------------------ public API

    public AppSettings Settings { get { lock (_lock) return _settings; } }
    public bool Paused => _paused;
    public List<LibraryInfo> Libraries { get { lock (_lock) return _libraries.ToList(); } }

    public void ApplySettings(AppSettings s)
    {
        bool watchTurnedOn;
        List<string> addedExclusions;
        s.ExcludedGames = AppSettings.NormalizeKeys(s.ExcludedGames);
        lock (_lock)
        {
            watchTurnedOn = s.WatchSteamUpdates && !_settings.WatchSteamUpdates && _state.ActiveRun == RunKind.None;
            addedExclusions = s.ExcludedGames.Where(k => !_settings.IsGameExcluded(k)).ToList();
            _settings = s;
        }
        _monitor.TreatFullscreenAsGame = s.TreatFullscreenAsGame;
        if (s.StartWithWindows is bool auto) Integration.SetAutoStart(auto);
        s.Save();
        Log.Write("Settings saved.");
        if (addedExclusions.Count > 0) QueueNewExclusions(addedExclusions);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            RefreshLibraries();
            if (watchTurnedOn) RunGuarded("Watch enabled ACF scan", () => ScanSteamManifests("Watch enabled"));
        });
        _wake.Set();
    }

    public void RunNow()
    {
        _manualRequested = true;
        _paused = false;
        Log.Write("Run Now requested (full walk, game log ignored).");
        _wake.Set();
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        Log.Write(paused ? "Paused by user." : "Resumed by user.");
        _wake.Set();
    }

    public void ClearSkipList()
    {
        _skip.Clear();
        Log.Write("Skip list cleared.");
    }

    public void ResetGameLog()
    {
        lock (_lock)
        {
            _gameLog.Steam.Clear();
            _gameLog.Folders.Clear();
            _gameLog.Save();
        }
        Log.Write("Game/folder log reset.");
        ThreadPool.QueueUserWorkItem(_ => RefreshLibraries());
    }

    public void Rescan() => ThreadPool.QueueUserWorkItem(_ => RefreshLibraries());

    public EngineStatus GetStatus()
    {
        var st = new EngineStatus();
        string volume;
        lock (_lock)
        {
            st.Phase = _paused || _parked.IsSet ? Phase.Paused : _phase;
            st.WaitReason = _waitReason;
            st.HaltNotice = HaltNotice();
            st.Library = _curLib;
            st.Game = _curGame;
            st.File = _curFile;
            st.Run = _state.ActiveRun;
            st.RunFilesProcessed = _state.RunFilesProcessed;
            st.RunFilesCompressed = _state.RunFilesCompressed;
            st.RunBytesSaved = _state.RunBytesSaved;
            (st.TotalFilesCompressed, st.TotalBytesSaved) = _state.TotalSavings();
            st.PendingTriggers = _state.PendingTriggerKeys.Count;
            st.LastRunCompletedUtc = _state.LastRunCompletedUtc;
            st.NextSchedule = NextScheduleText();
            st.DecompressStuck = _state.DecompressStuck;
            volume = _curVolume;
        }
        st.SkipListCount = _skip.Count;
        st.CpuOther = _monitor.OtherCpuSmoothed;
        if (volume.Length > 0)
        {
            double other = _monitor.OtherDiskBytesPerSec(volume);
            st.DiskOtherMBps = other < 0 ? -1 : other / 1048576.0;
            double total = _monitor.TotalDiskBytesPerSec(volume);
            st.DiskTotalMBps = total < 0 ? -1 : total / 1048576.0;
        }
        return st;
    }

    /// <summary>Completed / total units across supported libraries (from gamelog.json at startup, live afterwards).</summary>
    public (int Done, int Total) CompletedTotals()
    {
        lock (_lock)
        {
            var supported = _libraries.Where(l => l.Supported).ToList();
            return (supported.Sum(l => l.CompletedCount), supported.Sum(l => l.UnitCount));
        }
    }

    /// <summary>Flush run state now (Windows shutdown / logoff).</summary>
    public void SaveNow()
    {
        lock (_lock)
        {
            try { _state.Save(); } catch { /* best effort during shutdown */ }
        }
    }

    // ------------------------------------------------------------------ helpers

    private void SetPhase(Phase phase, string reason)
    {
        lock (_lock) { _phase = phase; _waitReason = reason; }
    }

    private string CurrentWaitReason { get { lock (_lock) return _waitReason; } }

    /// <summary>Runs work on a thread-pool or timer thread; an exception is logged instead of ending the process.</summary>
    private static void RunGuarded(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Write($"{what} failed: {ex}"); }
    }

    /// <summary>Stops the worker after the current file (no timeout; see <see cref="BeginStop"/>), then saves and cleans up.</summary>
    public void Dispose()
    {
        BeginStop();
        if (_workerStarted) _worker.Join();
        SaveNow();
        DisposeWatchers();
        _debounceTimer.Dispose();
        _monitor.Dispose();
    }
}
