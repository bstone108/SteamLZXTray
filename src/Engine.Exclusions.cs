namespace SteamLZXTray;

/// <summary>Exclusion list checkboxes, prune-on-rescan, and the persisted verify queue (decompress or compress).</summary>
internal sealed partial class Engine
{
    private volatile bool _applyingGameList;

    /// <summary>Installed Steam games and existing custom folders, with the current checked (excluded) state.</summary>
    public List<ExcludableItem> GetGameListItems()
    {
        AppSettings settings;
        List<LibraryInfo> libs;
        lock (_lock)
        {
            settings = _settings;
            libs = _libraries.ToList();
        }
        var items = LibraryDiscovery.ListInstalledExcludable(libs, settings);
        foreach (var item in items)
            item.Excluded = settings.IsGameExcluded(item.Key);
        return items;
    }

    /// <summary>
    /// Apply an Exclusion list checkbox immediately: persist the desired state, and queue verification so the
    /// game is decompressed (checked, top priority) or compressed (unchecked). The last click replaces
    /// any previous queued action for that game.
    /// </summary>
    public void SetGameExcluded(string key, bool excluded)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        string label = key;
        var action = excluded ? GameListAction.Decompress : GameListAction.Compress;
        lock (_lock)
        {
            var item = LibraryDiscovery.ListInstalledExcludable(_libraries, _settings)
                .FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (item != null) label = item.DisplayName;

            if (excluded)
            {
                if (!_settings.IsGameExcluded(key))
                    _settings.ExcludedGames.Add(key);
            }
            else
                _settings.ExcludedGames.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));

            _state.SetGameListAction(key, action);
            _settings.Save();
            _state.Save();
        }
        if (excluded)
            Log.Write($"Exclusion list: {label} checked; queued to decompress immediately (takes priority over compression, not idle-gated).");
        else
            Log.Write($"Exclusion list: {label} unchecked; queued to verify and compress.");
        ThreadPool.QueueUserWorkItem(_ => RefreshLibraries());
        _wake.Set();
    }

    private bool HasPendingDecompress
    {
        get { lock (_lock) return _state.GameListKeys(GameListAction.Decompress).Count > 0; }
    }

    private bool HasPendingCompressVerify
    {
        get { lock (_lock) return _state.GameListKeys(GameListAction.Compress).Count > 0; }
    }

    private bool HasPendingGameListWork => HasPendingDecompress || HasPendingCompressVerify;

    /// <summary>
    /// Stop a compression walk at the next file boundary when Exclusion list work is waiting.
    /// Decompress is always first; an unchecked game's compress-verify also preempts a regular pass.
    /// </summary>
    private bool ShouldPreemptCompression => !_applyingGameList && HasPendingGameListWork;

    /// <summary>
    /// Apply queued Exclusion list actions: every pending decompress (top priority), then compress-and-verify.
    /// Incomplete work (in use, pause, exit) stays queued. Returns true if anything is still pending.
    /// </summary>
    private bool ProcessGameListQueue()
    {
        if (HasPendingDecompress) ProcessPendingDecompress();
        if (!_stop && !HasPendingDecompress && HasPendingCompressVerify) ProcessPendingCompressVerify();
        return HasPendingGameListWork;
    }

    private bool ProcessPendingDecompress()
    {
        List<string> keys;
        lock (_lock) keys = _state.GameListKeys(GameListAction.Decompress);
        if (keys.Count == 0) return false;

        _applyingGameList = true;
        EnterDecompressPriority();
        try
        {
            foreach (var key in keys)
            {
                if (_stop) return true;
                if (!StillQueued(key, GameListAction.Decompress)) continue;

                var unit = ResolveGameListUnit(key);
                if (unit == null)
                {
                    Log.Write($"Exclusion list decompress skipped (no longer installed): {key}");
                    ClearGameListAction(key);
                    continue;
                }

                SetCurrentUnitStatus(unit);
                Log.Write($"Decompressing excluded game: {unit.DisplayName} ({unit.Root})");
                bool finished = DecompressUnit(unit);
                if (!finished) return HasPendingDecompress;
                ClearGameListAction(key);
            }
        }
        finally
        {
            _applyingGameList = false;
            LeaveDecompressPriority();
            ClearStatusIfIdle();
        }
        return HasPendingDecompress;
    }

    private bool ProcessPendingCompressVerify()
    {
        List<string> keys;
        lock (_lock) keys = _state.GameListKeys(GameListAction.Compress);
        if (keys.Count == 0) return false;

        _applyingGameList = true;
        try
        {
            foreach (var key in keys)
            {
                if (_stop) return true;
                if (HasPendingDecompress) return true; // newly checked game takes priority
                if (!StillQueued(key, GameListAction.Compress)) continue;

                var unit = ResolveGameListUnit(key);
                if (unit == null)
                {
                    Log.Write($"Exclusion list compress skipped (no longer installed): {key}");
                    ClearGameListAction(key);
                    continue;
                }

                SetCurrentUnitStatus(unit);
                Log.Write($"Verifying and compressing {unit.DisplayName} ({unit.Root})");
                var result = WalkUnit(unit, resumeRel: null);
                if (result == UnitResult.Aborted)
                    return HasPendingGameListWork;
                if (result == UnitResult.Completed)
                {
                    MarkUnitComplete(unit);
                    ClearGameListAction(key);
                }
                else
                    Log.Write($"{unit.DisplayName}: some files were in use; will retry.");
            }
        }
        finally
        {
            _applyingGameList = false;
            ClearStatusIfIdle();
        }
        return HasPendingCompressVerify;
    }

    private bool StillQueued(string key, GameListAction action)
    {
        lock (_lock) return _state.HasGameListAction(key, action);
    }

    private void ClearGameListAction(string key)
    {
        lock (_lock)
        {
            if (_state.RemoveGameListAction(key)) _state.Save();
        }
    }

    private void SetCurrentUnitStatus(WorkUnit u)
    {
        lock (_lock)
        {
            _curLib = u.Library.Path;
            _curGame = u.DisplayName;
            _curFile = "";
            _curVolume = u.Library.VolumeRoot;
        }
    }

    private void ClearStatusIfIdle()
    {
        lock (_lock)
        {
            if (_state.ActiveRun == RunKind.None)
                _curLib = _curGame = _curFile = _curVolume = "";
        }
    }

    private WorkUnit? ResolveGameListUnit(string key)
    {
        var settings = Settings;
        var libs = LibraryDiscovery.Discover(settings);
        var item = LibraryDiscovery.ListInstalledExcludable(libs, settings)
            .FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item == null || !Directory.Exists(item.Root)) return null;
        var lib = libs.FirstOrDefault(l => l.Path.Equals(item.LibraryPath, StringComparison.OrdinalIgnoreCase));
        var unit = new WorkUnit
        {
            Key = item.Key,
            DisplayName = item.DisplayName,
            Root = item.Root,
            Recursive = true,
            Library = lib ?? new LibraryInfo
            {
                Path = item.LibraryPath,
                WalkRoot = item.Root,
                VolumeRoot = item.VolumeRoot,
            },
        };
        if (string.IsNullOrEmpty(unit.Library.VolumeRoot))
            unit.Library.VolumeRoot = Native.VolumeRoot(item.Root) ?? "";
        // Steam games keep ACF so completion can be recorded in the game log.
        if (AppSettings.IsSteamExclusionKey(item.Key) && lib != null)
        {
            string appId = item.Key[(item.Key.LastIndexOf('|') + 1)..];
            string manifest = Path.Combine(lib.SteamAppsDir, $"appmanifest_{appId}.acf");
            unit.Acf = AcfInfo.Read(manifest);
        }
        return unit;
    }

    /// <summary>Walk a unit and remove WOF backing from compressed files. Returns true if the key can leave the queue.</summary>
    private bool DecompressUnit(WorkUnit u)
    {
        int removed = 0, inUse = 0, failed = 0;
        bool finished = DecompressDir(u, u.Root, "", ref removed, ref inUse, ref failed);
        if (!finished)
        {
            if (_stop) Log.Write($"{u.DisplayName}: decompression paused at the current file (will resume).");
            return false;
        }
        if (inUse > 0)
        {
            Log.Write($"{u.DisplayName}: decompressed {removed} file(s); {inUse} in use, will retry.");
            return false;
        }
        if (failed > 0)
            Log.Write($"{u.DisplayName}: decompressed {removed} file(s); {failed} failed, will retry.");
        else
            Log.Write($"{u.DisplayName}: decompressed {removed} file(s).");
        return failed == 0;
    }

    /// <returns>False if the walk must stop before this unit is fully handled.</returns>
    private bool DecompressDir(WorkUnit u, string full, string rel, ref int removed, ref int inUse, ref int failed)
    {
        var entries = FileOps.List(full, out int err);
        if (err != 0)
        {
            Log.Write($"Cannot list {full} (Win32 {err})");
            return true;
        }
        foreach (var e in entries)
        {
            if (_stop) return false;
            if (!StillQueued(u.Key, GameListAction.Decompress)) return true;

            string childFull = Path.Combine(full, e.Name);
            string childRel = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
            if (e.IsDirectory)
            {
                if (e.IsReparse || !u.Recursive) continue;
                if (!DecompressDir(u, childFull, childRel, ref removed, ref inUse, ref failed)) return false;
                continue;
            }
            if (!FileOps.IsWofCompressed(e)) continue;
            if (!WaitUnlessPaused()) return false;
            if (!StillQueued(u.Key, GameListAction.Decompress)) return true;
            lock (_lock) _curFile = childRel;
            var r = FileOps.DecompressWof(childFull, out string detail);
            _monitor.AddAttributedIo(e.Size);
            switch (r)
            {
                case DecompressResult.Removed:
                    removed++;
                    break;
                case DecompressResult.NotCompressed:
                case DecompressResult.Gone:
                    break;
                case DecompressResult.InUse:
                    inUse++;
                    break;
                default:
                    failed++;
                    Log.Write($"Decompress failed: {childRel} ({detail})");
                    break;
            }
        }
        return true;
    }

    /// <summary>
    /// Drop saved exclusions (and their queued Exclusion list actions) for games that are no longer installed
    /// or custom folders that no longer exist. Conservative: Steam keys are kept if Steam wasn't found
    /// or that library's manifests could not be listed.
    /// </summary>
    private void PruneExclusions(List<LibraryInfo> libs, AppSettings settings)
    {
        var keep = LibraryDiscovery.ExclusionKeepKeys(libs, settings);
        var catalogued = LibraryDiscovery.CataloguedSteamLibraryPaths(libs);
        bool steamFound = LibraryDiscovery.FindSteamPath() != null || libs.Any(l => l.Kind == LibraryKind.Steam);
        List<string> remove;
        lock (_lock) remove = AppSettings.KeysToPrune(settings.ExcludedGames, keep, catalogued, steamFound);
        // Also drop queued actions for keys that would be pruned, including unchecked (compress) items.
        List<string> dropActions;
        lock (_lock)
        {
            dropActions = _state.PendingGameListActions
                .Select(x => x.Key)
                .Where(k =>
                {
                    if (keep.Contains(k)) return false;
                    if (AppSettings.IsSteamExclusionKey(k))
                    {
                        if (!steamFound) return false;
                        string? lib = AppSettings.SteamKeyLibraryPath(k);
                        if (lib == null || !catalogued.Contains(lib)) return false;
                    }
                    return true;
                })
                .ToList();
        }
        if (remove.Count == 0 && dropActions.Count == 0) return;
        var drop = new HashSet<string>(remove.Concat(dropActions), StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            int n = settings.ExcludedGames.RemoveAll(k => drop.Contains(k));
            int p = _state.PendingGameListActions.RemoveAll(x => drop.Contains(x.Key));
            if (n > 0) settings.Save();
            if (p > 0) _state.Save();
        }
        if (remove.Count > 0)
            Log.Write($"Removed {remove.Count} exclusion(s) for games or folders that are no longer installed.");
    }

    /// <summary>Queue decompress for games newly added to the exclusion list (e.g. via settings.json).</summary>
    private void QueueNewExclusions(IEnumerable<string> keys)
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var key in keys)
            {
                _state.SetGameListAction(key, GameListAction.Decompress);
                n++;
            }
            if (n > 0) _state.Save();
        }
        if (n > 0)
            Log.Write($"Queued {n} newly excluded game(s) to decompress immediately (takes priority over compression, not idle-gated).");
    }
}
