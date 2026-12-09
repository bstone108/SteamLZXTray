namespace SteamLZXTray;

/// <summary>Library discovery, Steam manifest (ACF) watchers and the full ACF scans that back them up.</summary>
internal sealed partial class Engine
{
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly HashSet<string> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _debounceTimer;
    /// <summary>Serializes watcher batches and full ACF scans so they do not overlap.</summary>
    private readonly object _scanLock = new();

    private bool PassActive { get { lock (_lock) return _state.ActiveRun != RunKind.None; } }

    // ------------------------------------------------------------------ libraries

    private void RefreshLibraries()
    {
        try
        {
            AppSettings s = Settings;
            var libs = LibraryDiscovery.Discover(s);
            var units = LibraryDiscovery.BuildUnits(libs);
            LibraryDiscovery.ApplyExclusionCounts(libs, units, s);
            PruneExclusions(libs, s);
            AlignSharedExclusions(libs, s);
            lock (_lock) AssignLibraryCounts(libs, units, s);
            foreach (var lib in libs)
                Log.Write($"Library [{lib.Kind}] {lib.Path}: {lib.Status}" + (lib.Supported ? $" ({lib.UnitCount} units, {lib.CompletedCount} done)" : ""));
            _monitor.SetGameRoots(libs.SelectMany(LibraryDiscovery.MonitorRoots));
            foreach (var l in libs.Where(l => l.Supported)) _monitor.WatchDrive(l.VolumeRoot);
            lock (_lock) _libraries = libs;
            SetupWatchers(libs, s.WatchSteamUpdates);
            LibrariesChanged?.Invoke();
        }
        catch (Exception ex) { Log.Write("Library refresh failed: " + ex); }
    }

    // ------------------------------------------------------------------ live watchers

    private void SetupWatchers(List<LibraryInfo> libs, bool enabled)
    {
        lock (_watchers)
        {
            DisposeWatchers();
            if (!enabled) return;
            foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && l.Supported && Directory.Exists(l.SteamAppsDir)))
            {
                WatchAcfDir(lib.SteamAppsDir, "appmanifest_*.acf");
                string workshop = Path.Combine(lib.SteamAppsDir, "workshop");
                if (Directory.Exists(workshop)) WatchAcfDir(workshop, "appworkshop_*.acf");
            }
            Log.Write($"Watching {_watchers.Count} steamapps folder(s) for Steam updates.");
        }
    }

    private void WatchAcfDir(string dir, string filter)
    {
        try
        {
            var w = new FileSystemWatcher(dir, filter)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
                InternalBufferSize = 64 * 1024,
            };
            w.Changed += (_, e) => OnManifest(e.FullPath);
            w.Created += (_, e) => OnManifest(e.FullPath);
            w.Renamed += (_, e) => OnManifest(e.FullPath);
            w.Error += (_, e) => OnWatcherError(e.GetException());
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        catch (Exception ex) { Log.Write($"Cannot watch {dir}: {ex.Message}"); }
    }

    private void DisposeWatchers()
    {
        lock (_watchers)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
        }
    }

    private void OnManifest(string path)
    {
        if (!path.EndsWith(".acf", StringComparison.OrdinalIgnoreCase)) return;
        lock (_debounce) _debounce.Add(path);
        _debounceTimer.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
    }

    private void OnWatcherError(Exception ex)
    {
        Log.Write("Manifest watcher error: " + ex.Message);
        if (!Settings.WatchSteamUpdates) return;
        if (PassActive)
        {
            Log.Write("Watcher error during a pass; the end-of-pass full ACF scan will catch any missed updates.");
            return;
        }
        ThreadPool.QueueUserWorkItem(_ => RunGuarded("Watcher error ACF scan", () => ScanSteamManifests("Watcher error")));
    }

    /// <summary>Handles a debounced batch of watcher hits (timer thread).</summary>
    private void ProcessDebouncedManifests()
    {
        string[] paths;
        lock (_debounce) { paths = _debounce.ToArray(); _debounce.Clear(); }
        bool queued = false;
        bool workshop = false;
        lock (_scanLock)
        {
            foreach (var path in paths)
            {
                if (InstallLayout.AppIdFromWorkshopFile(path) != null)
                {
                    workshop = true;
                    continue;
                }
                string manifest = path;
                var acf = AcfInfo.Read(manifest);
                if (acf == null) continue;
                string libPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, "..")).TrimEnd('\\');
                string key = LibraryDiscovery.SteamKey(libPath, acf.AppId);
                if (TryQueueWatcherHit(key, acf))
                {
                    Log.Write($"Steam update detected: {acf.Name} (build {acf.BuildId}) queued.");
                    queued = true;
                }
            }
            if (workshop && ReconcileWorkshop("Workshop file") > 0) queued = true;
        }
        if (queued) _wake.Set();
    }

    /// <summary>Queues the game if it is ready to compress and the install changed. Does not write the cached ACF baseline. A workshop file is not a game change.</summary>
    private bool TryQueueWatcherHit(string key, AcfInfo acf)
    {
        var now = SteamGameState.FromAcf(acf);
        var apps = LibraryDiscovery.AllApps(_libraries);
        string queueKey = apps.Count == 0 ? key : InstallLayout.CanonicalKey(apps, key);
        bool excluded = apps.Count == 0
            ? _settings.IsGameExcluded(key)
            : InstallLayout.GroupKeys(apps, key).Any(k => _settings.IsGameExcluded(k));
        lock (_lock)
        {
            bool seeded = _state.HasLastKnownSteamState;
            bool knownSame = seeded && _state.LastKnownSteamState.TryGetValue(key, out var prev) && prev.SameInstall(now);
            bool logMatches = !seeded && _gameLog.Steam.TryGetValue(key, out var logged) && logged.BuildId == acf.BuildId;
            bool queue = SteamUpdateQueue.ShouldQueue(
                acf.StateFlags,
                knownSame,
                seeded,
                logMatches,
                excluded,
                _state.PendingTriggerKeys.Contains(queueKey, StringComparer.OrdinalIgnoreCase));
            if (!queue) return false;
            _state.PendingTriggerKeys.Add(queueKey);
            _state.Save();
            return true;
        }
    }

    // ------------------------------------------------------------------ full ACF scans

    /// <summary>Fingerprint every Steam game in supported libraries (including ones not fully installed).</summary>
    private static Dictionary<string, SteamGameState> CaptureSteamSnapshot(AppSettings settings)
    {
        var snapshot = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, acf) in LibraryDiscovery.ReadSupportedSteamAcfs(LibraryDiscovery.Discover(settings)))
            snapshot[key] = SteamGameState.FromAcf(acf);
        return snapshot;
    }

    /// <summary>
    /// After a finished pass, full scan of every ACF (a backup; live watching stays on during the pass).
    /// Compares against the pass-start snapshot and last known state, and queues any game that is
    /// ready to compress and changed or new. Queuing does not write the cached ACF baseline.
    /// A queued or running update is left until the manifest settles.
    /// </summary>
    private void ScanAfterPass()
    {
        lock (_scanLock)
        {
            var current = CaptureSteamSnapshot(Settings);
            Dictionary<string, SteamGameState>? start = null;
            Dictionary<string, SteamGameState>? known = null;
            lock (_lock)
            {
                if (_state.HasPassStartSnapshot)
                    start = new Dictionary<string, SteamGameState>(_state.PassStartSnapshot, StringComparer.OrdinalIgnoreCase);
                if (_state.HasLastKnownSteamState)
                    known = new Dictionary<string, SteamGameState>(_state.LastKnownSteamState, StringComparer.OrdinalIgnoreCase);
            }

            if (!Settings.WatchSteamUpdates)
            {
                Log.Write("End-of-pass ACF scan skipped (Watch for Steam updates is off).");
                return;
            }

            var queued = QueueChangedGames(current, start, known, "End-of-pass scan");
            if (queued.Count > 0)
                Log.Write($"End-of-pass ACF scan: {queued.Count} game(s) queued for another pass: {string.Join(", ", queued)}.");
            else
                Log.Write("End-of-pass ACF scan: no games changed or were added during the pass.");
        }
    }

    /// <summary>
    /// Full ACF scan against last known state and, when a pass-start snapshot exists, against that too (the same
    /// compare as the end-of-pass scan). Used at startup, on a watcher buffer overflow, when watching is turned on,
    /// and as the post-pass re-check. Queuing does not write the cached ACF baseline. The first run with no baseline records current state without queueing every game.
    /// </summary>
    /// <param name="quietIfUnchanged">Skip the "none changed" log line (used for the post-pass re-check).</param>
    /// <param name="allowDuringPass">
    /// Startup sets this so games that changed while the app was closed are queued even if a pass will resume.
    /// Other callers leave it false; a pass in progress is left to the end-of-pass scan.
    /// </param>
    private void ScanSteamManifests(string reason, bool quietIfUnchanged = false, bool allowDuringPass = false)
    {
        lock (_scanLock)
        {
            if (!Settings.WatchSteamUpdates)
            {
                if (ReconcileWorkshop(reason) > 0) _wake.Set();
                if (!quietIfUnchanged) Log.Write($"{reason} ACF scan skipped (Watch for Steam updates is off).");
                return;
            }
            if (!allowDuringPass && PassActive)
            {
                Log.Write($"{reason} ACF scan skipped (a pass is in progress; the end-of-pass full scan will cover updates).");
                return;
            }

            var current = CaptureSteamSnapshot(Settings);
            Dictionary<string, SteamGameState>? start = null;
            Dictionary<string, SteamGameState>? known;
            lock (_lock)
            {
                if (!allowDuringPass && _state.ActiveRun != RunKind.None)
                {
                    Log.Write($"{reason} ACF scan skipped (a pass is in progress; the end-of-pass full scan will cover updates).");
                    return;
                }
                if (_state.HasPassStartSnapshot)
                    start = new Dictionary<string, SteamGameState>(_state.PassStartSnapshot, StringComparer.OrdinalIgnoreCase);
                known = _state.HasLastKnownSteamState
                    ? new Dictionary<string, SteamGameState>(_state.LastKnownSteamState, StringComparer.OrdinalIgnoreCase)
                    : null;
            }

            if (known == null)
            {
                // First run only: seed the baseline so every installed game is not queued. A pending update is
                // not recorded. Detections after this never write the cache; it is updated when a game is
                // processed through the normal compress path.
                int recorded = RememberSteamState(current);
                int waiting = current.Count - recorded;
                Log.Write($"{reason} ACF scan: recorded {recorded} game(s) as last known state (no prior baseline)."
                    + (waiting > 0 ? $" {waiting} game(s) have an update pending and were not recorded." : ""));
                if (ReconcileWorkshop(reason) > 0) _wake.Set();
                return;
            }

            var queued = QueueChangedGames(current, start, known, reason + " scan");
            if (queued.Count > 0)
            {
                Log.Write($"{reason} ACF scan: {queued.Count} game(s) queued: {string.Join(", ", queued)}.");
                _wake.Set();
            }
            else if (!quietIfUnchanged)
                Log.Write($"{reason} ACF scan: {current.Count} game(s) checked, none changed.");
            if (ReconcileWorkshop(reason) > 0) _wake.Set();
        }
    }

    /// <summary>
    /// Read every appworkshop file and either seed the manifest baseline (no queue) or queue items whose
    /// manifest changed. Caller holds <c>_scanLock</c>. Returns how many items were queued.
    /// </summary>
    private int ReconcileWorkshop(string reason)
    {
        var apps = ReadWorkshopApps(Settings);
        WorkshopQueue.Reconciliation result;
        List<string> labels;
        lock (_lock)
        {
            result = WorkshopQueue.Reconcile(
                apps,
                _state.HasWorkshopBaseline ? _state.WorkshopBaseline : null,
                _state.HasWorkshopBaseline,
                _settings.CompressWorkshop,
                _state.PendingWorkshopKeys,
                _settings.IsGameExcluded);
            if (!result.Seeded && !result.Changed) return 0;
            _state.WorkshopBaseline = result.Baseline;
            if (result.Seeded) _state.HasWorkshopBaseline = true;
            labels = new List<string>();
            foreach (var change in result.Queue)
            {
                string key = WorkshopQueue.ItemKey(change.AppKey, change.ItemId);
                if (!SteamUpdateQueue.LeaveQueued(_state.PendingWorkshopKeys, key)) continue;
                labels.Add(change.ItemId);
            }
            _state.Save();
        }
        if (result.Seeded)
            Log.Write($"{reason}: recorded workshop manifests ({result.Baseline.Count} app(s)); nothing queued.");
        else if (labels.Count > 0)
            Log.Write($"{reason}: {labels.Count} workshop item(s) queued (the game is not): {string.Join(", ", labels)}.");
        return labels.Count;
    }

    private static List<WorkshopQueue.AppView> ReadWorkshopApps(AppSettings settings)
    {
        var list = new List<WorkshopQueue.AppView>();
        foreach (var lib in LibraryDiscovery.Discover(settings))
        {
            if (lib.Kind != LibraryKind.Steam || !lib.Supported || !Directory.Exists(lib.SteamAppsDir)) continue;
            string dir = Path.Combine(lib.SteamAppsDir, "workshop");
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "appworkshop_*.acf"); }
            catch { continue; }
            foreach (var file in files)
            {
                string? appId = InstallLayout.AppIdFromWorkshopFile(file);
                if (appId == null) continue;
                string text;
                try { text = File.ReadAllText(file); }
                catch { continue; }
                bool downloads = WorkshopQueue.FolderHoldsFiles(WorkshopQueue.DownloadFolder(lib.SteamAppsDir, appId));
                bool temp = WorkshopQueue.FolderHoldsFiles(WorkshopQueue.TempFolder(lib.SteamAppsDir, appId));
                list.Add(WorkshopQueue.Parse(LibraryDiscovery.SteamKey(lib.Path, appId), text, downloads, temp));
            }
        }
        return list;
    }

    /// <summary>
    /// Queues every ready-to-compress game whose install differs from the pass-start snapshot (when given) or from the last
    /// known state (when given). Returns the display names queued, for the log. UpdateRequired alone is not a difference.
    /// </summary>
    private List<string> QueueChangedGames(
        Dictionary<string, SteamGameState> current,
        Dictionary<string, SteamGameState>? passSnapshot,
        Dictionary<string, SteamGameState>? lastKnown,
        string logPrefix)
    {
        // lastKnown / passSnapshot are read-only here: queuing a detection must not write the cached ACF baseline.
        List<string> already;
        lock (_lock) already = _state.PendingTriggerKeys.ToList();
        var found = SteamUpdateQueue.DetectChanges(current, passSnapshot, lastKnown, Settings.IsGameExcluded, already);
        var apps = LibraryDiscovery.AllApps(_libraries.Count > 0 ? _libraries : LibraryDiscovery.Discover(Settings));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collapsed = new List<SteamUpdateQueue.Detection>();
        foreach (var hit in found)
        {
            string key = apps.Count == 0 ? hit.Key : InstallLayout.CanonicalKey(apps, hit.Key);
            if (seen.Add(key)) collapsed.Add(hit with { Key = key });
        }
        var queued = new List<string>();
        foreach (var hit in collapsed)
        {
            lock (_lock)
            {
                if (_state.PendingTriggerKeys.Contains(hit.Key, StringComparer.OrdinalIgnoreCase)) continue;
                _state.PendingTriggerKeys.Add(hit.Key);
            }
            string label = string.IsNullOrEmpty(hit.State.Name) ? hit.Key : hit.State.Name;
            Log.Write($"{logPrefix}: {label} (build {hit.State.BuildId}) {hit.Why}; queued.");
            queued.Add(label);
        }
        if (queued.Count > 0)
            lock (_lock) _state.Save();
        return queued;
    }

    /// <summary>First-run baseline only. Later detections must not call this; use <see cref="RecordProcessedSteamState"/> after a compress walk. Pending games are omitted. Returns how many were recorded.</summary>
    private int RememberSteamState(Dictionary<string, SteamGameState> current)
    {
        var baseline = SteamUpdateQueue.BaselineWithoutPending(current);
        lock (_lock)
        {
            _state.LastKnownSteamState = baseline;
            _state.HasLastKnownSteamState = true;
            _state.Save();
        }
        return baseline.Count;
    }

    /// <summary>Update the cached ACF fingerprint for one game after it was walked and marked complete. A pending state is not recorded.</summary>
    private void RecordProcessedSteamState(string key, SteamGameState now)
    {
        if (!SteamUpdateQueue.RecordProcessed(_state.LastKnownSteamState, key, now)) return;
        _state.HasLastKnownSteamState = true;
        _state.Save();
    }
}
