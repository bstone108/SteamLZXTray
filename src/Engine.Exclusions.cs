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
        lock (_lock) ExclusionListSync.ApplyFlags(items, settings, _state);
        return items;
    }

    /// <summary>
    /// Apply an Exclusion list checkbox immediately. Checking only adds the Pending flag; the decompress
    /// tracker does the rest. Unchecking only clears that game's Pending and Complete flags (and its game-log
    /// completion) and immediately queues the game for normal compression (persisted, normal priority, idle limits).
    /// </summary>
    public void SetGameExcluded(string key, bool excluded)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var apps = LibraryDiscovery.AllApps(_libraries);
        List<InstallLayout.ExclusionRow> rows;
        string label = key;
        lock (_lock)
        {
            var items = LibraryDiscovery.ListInstalledExcludable(_libraries, _settings);
            rows = items.Select(i => new InstallLayout.ExclusionRow
            {
                Key = i.Key,
                Excluded = _settings.IsGameExcluded(i.Key),
                Pending = _state.IsDecompressPending(i.Key),
                Complete = _state.IsDecompressComplete(i.Key),
            }).ToList();
            var item = items.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (item != null) label = item.DisplayName;
        }
        if (!rows.Any(r => r.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) return;
        var group = InstallLayout.ToggleExclusion(apps, rows, key, excluded);
        string canon = InstallLayout.CanonicalKey(apps, key);
        lock (_lock)
        {
            ApplyExclusionRows(rows);
            if (!excluded)
            {
                foreach (var k in group)
                {
                    _state.GameSavings.Remove(k);
                    _gameLog.Remove(k);
                }
                _gameLog.Save();
                _state.UncheckAndQueueCompress(canon);
                if (_state.PendingGameListActions.Count == 0) _state.DecompressStuck = false;
            }
            _settings.Save();
            SaveExclusionStateAndNotify();
        }
        if (excluded)
            Log.Write($"Exclusion list: {label} checked; the shared folder is Pending decompress once (takes priority over compression, not idle-gated).");
        else
            Log.Write($"Exclusion list: {label} unchecked; shared apps restored and the folder queued once for normal compression.");
        ThreadPool.QueueUserWorkItem(_ => RefreshLibraries());
        _wake.Set();
    }

    /// <summary>Apps that share a folder stay excluded together, with the same pending or complete flag.</summary>
    private void AlignSharedExclusions(List<LibraryInfo> libs, AppSettings settings)
    {
        var apps = LibraryDiscovery.AllApps(libs);
        if (apps.Count == 0) return;
        List<InstallLayout.ExclusionRow> rows;
        lock (_lock)
        {
            rows = LibraryDiscovery.ListInstalledExcludable(libs, settings).Select(i => new InstallLayout.ExclusionRow
            {
                Key = i.Key,
                Excluded = settings.IsGameExcluded(i.Key),
                Pending = _state.IsDecompressPending(i.Key),
                Complete = _state.IsDecompressComplete(i.Key),
            }).ToList();
        }
        if (!InstallLayout.AlignExclusion(apps, rows)) return;
        lock (_lock)
        {
            ApplyExclusionRows(rows);
            settings.Save();
            SaveExclusionStateAndNotify();
        }
    }

    /// <summary>Caller holds _lock. Copies row flags into settings and state. Does not queue compression.</summary>
    private void ApplyExclusionRows(IEnumerable<InstallLayout.ExclusionRow> rows)
    {
        foreach (var row in rows)
        {
            bool was = _settings.IsGameExcluded(row.Key);
            if (row.Excluded && !was) _settings.ExcludedGames.Add(row.Key);
            if (!row.Excluded) _settings.ExcludedGames.RemoveAll(k => k.Equals(row.Key, StringComparison.OrdinalIgnoreCase));
            if (row.Pending)
            {
                if (!_state.IsDecompressPending(row.Key)) _state.SetPendingDecompress(row.Key);
                else _state.CompletedDecompressKeys.RemoveAll(k => k.Equals(row.Key, StringComparison.OrdinalIgnoreCase));
            }
            else if (row.Complete)
            {
                _state.RemoveGameListAction(row.Key);
                if (!_state.IsDecompressComplete(row.Key)) _state.CompletedDecompressKeys.Add(row.Key);
            }
            else _state.ClearDecompressFlags(row.Key);
        }
    }

    private bool HasPendingDecompress
    {
        get { lock (_lock) return _state.GameListKeys(GameListAction.Decompress).Count > 0; }
    }

    private bool HasPendingGameListWork => HasPendingDecompress;

    /// <summary>
    /// Stop a compression walk at the next file boundary when a Pending Exclusion list decompress is waiting.
    /// </summary>
    private bool ShouldPreemptCompression => !_applyingGameList && HasPendingDecompress;

    /// <summary>
    /// Apply pending Exclusion list decompress jobs (top priority). Incomplete work stays Pending.
    /// Returns true if anything is still pending.
    /// </summary>
    private bool ProcessGameListQueue()
    {
        if (HasPendingDecompress) ProcessPendingDecompress();
        return HasPendingDecompress;
    }

    private bool ProcessPendingDecompress()
    {
        List<string> keys;
        lock (_lock) keys = _state.GameListKeys(GameListAction.Decompress);
        if (keys.Count == 0) return false;

        _applyingGameList = true;
        EnterDecompressPriority();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var key in keys)
            {
                if (Halting) return true;
                if (handled.Contains(key) || !StillQueued(key, GameListAction.Decompress)) continue;

                var unit = ResolveGameListUnit(key);
                if (unit == null)
                {
                    Log.Write($"Exclusion list decompress skipped (no longer installed): {key}");
                    lock (_lock)
                    {
                        _state.ClearDecompressFlags(key);
                        SaveExclusionStateAndNotify();
                    }
                    continue;
                }

                var group = unit.AppKeys.Count > 0 ? unit.AppKeys : new List<string> { key };
                foreach (var g in group) handled.Add(g);
                SetCurrentUnitStatus(unit);
                Log.Write($"Decompressing excluded game: {unit.DisplayName} ({string.Join("; ", UnitRoots(unit))})");
                bool finished = DecompressUnit(unit);
                if (!finished) return HasPendingDecompress;
                // group is every app on the shared folder, so they leave Pending together.
                lock (_lock)
                    ExclusionListSync.CompletePending(_state, group, _state.Save, NotifyGameListChanged);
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

    private bool StillQueued(string key, GameListAction action)
    {
        lock (_lock) return _state.HasGameListAction(key, action);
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
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam))
        {
            var walk = LibraryDiscovery.WalksFor(lib).FirstOrDefault(w =>
                w.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                || w.AppKeys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)));
            if (walk == null || walk.Roots.Count == 0 || !walk.Roots.Any(Directory.Exists)) continue;
            return LibraryDiscovery.ToUnit(lib, walk);
        }
        var item = LibraryDiscovery.ListInstalledExcludable(libs, settings)
            .FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item == null || !Directory.Exists(item.Root)) return null;
        var owner = libs.FirstOrDefault(l => l.Path.Equals(item.LibraryPath, StringComparison.OrdinalIgnoreCase));
        var unit = new WorkUnit
        {
            Key = item.Key,
            DisplayName = item.DisplayName,
            Root = item.Root,
            Recursive = true,
            Library = owner ?? new LibraryInfo
            {
                Path = item.LibraryPath,
                WalkRoot = item.Root,
                VolumeRoot = item.VolumeRoot,
            },
        };
        if (string.IsNullOrEmpty(unit.Library.VolumeRoot))
            unit.Library.VolumeRoot = Native.VolumeRoot(item.Root) ?? "";
        // Steam games keep ACF so completion can be recorded in the game log.
        if (AppSettings.IsSteamExclusionKey(item.Key) && owner != null)
        {
            string appId = item.Key[(item.Key.LastIndexOf('|') + 1)..];
            string manifest = Path.Combine(owner.SteamAppsDir, $"appmanifest_{appId}.acf");
            unit.Acf = AcfInfo.Read(manifest);
        }
        return unit;
    }

    /// <summary>
    /// Walk a unit and remove WOF backing from every file (the skip list is ignored).
    /// Returns true if the key can leave Pending (Complete). A stuck 0-file result stays Pending.
    /// </summary>
    private bool DecompressUnit(WorkUnit u)
    {
        int removed = 0, inUse = 0, failed = 0;
        bool finished = true;
        foreach (var root in UnitRoots(u))
        {
            if (!DecompressDir(u, root, "", ref removed, ref inUse, ref failed)) { finished = false; break; }
        }
        if (!finished)
        {
            if (Halting) Log.Write($"{u.DisplayName}: decompression paused at the current file (will resume).");
            return false;
        }
        if (inUse > 0)
        {
            Log.Write($"{u.DisplayName}: decompressed {removed} file(s); {inUse} in use, will retry.");
            return false;
        }
        if (failed > 0)
        {
            Log.Write($"{u.DisplayName}: decompressed {removed} file(s); {failed} failed, will retry.");
            if (removed == 0)
            {
                // Files report WOF but none could be unpacked.
                lock (_lock) { _state.DecompressStuck = true; SaveExclusionStateAndNotify(); }
                Log.Write($"{u.DisplayName}: decompress stuck, reboot may fix.");
            }
            return false;
        }

        int purged = _skip.RemoveUnder(u.Root);
        if (purged > 0)
            Log.Write($"Purged {purged} skip-list entries for {u.DisplayName}.");
        lock (_lock) _state.DecompressStuck = false;
        var keys = u.AppKeys.Count > 0 ? u.AppKeys : new List<string> { u.Key };
        foreach (var k in keys) SetGameSavings(k, null); // nothing is compressed any more: this folder's saved figure is 0
        Log.Write($"{u.DisplayName}: decompressed {removed} file(s).");
        return true;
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
            if (Halting) return false;
            if (!StillQueued(u.Key, GameListAction.Decompress)) return true;

            string childFull = Path.Combine(full, e.Name);
            string childRel = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
            if (e.IsDirectory)
            {
                if (e.IsReparse || !u.Recursive) continue;
                if (!DecompressDir(u, childFull, childRel, ref removed, ref inUse, ref failed)) return false;
                continue;
            }
            // Ignore the skip list and the listing's WOF tag: check or decompress every file
            // (a file can be falsely skip-listed, or WOF may not show as a reparse tag).
            if (IsNonWofReparseFile(e)) continue;
            if (!WaitUnlessPaused()) return false;
            if (!StillQueued(u.Key, GameListAction.Decompress)) return true;
            lock (_lock) _curFile = childRel;
            // DecompressWof asks the WOF filter first (the listing hides the tag), and verifies afterwards.
            var r = FileOps.DecompressWof(childFull, out string detail);
            switch (r)
            {
                case DecompressResult.Removed:
                    removed++;
                    _monitor.AddAttributedIo(e.Size);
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
            int c = _state.CompletedDecompressKeys.RemoveAll(k => drop.Contains(k));
            if (_state.PendingGameListActions.Count == 0) _state.DecompressStuck = false;
            if (n > 0) settings.Save();
            if (p > 0 || c > 0 || n > 0) SaveExclusionStateAndNotify();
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
                _state.SetPendingDecompress(key);
                n++;
            }
            if (n > 0) SaveExclusionStateAndNotify();
        }
        if (n > 0)
            Log.Write($"Queued {n} newly excluded game(s) to decompress immediately (takes priority over compression, not idle-gated).");
    }

    /// <summary>Caller holds <c>_lock</c>. Persist Pending/Complete (or the stuck flag) and repaint the open list. Not a library rescan.</summary>
    private void SaveExclusionStateAndNotify() =>
        ExclusionListSync.SaveAndNotify(_state.Save, NotifyGameListChanged);

    /// <summary>Posted to the UI thread by <see cref="MainForm"/>. Must not call back into the engine.</summary>
    private void NotifyGameListChanged()
    {
        try { GameListChanged?.Invoke(); }
        catch (Exception ex) { Log.Write("Exclusion list notify failed: " + ex.Message); }
    }

    /// <summary>File-level symlink/junction/etc. (known non-WOF tag). WOF and tag 0 are still checked.</summary>
    private static bool IsNonWofReparseFile(in FileEntry e) =>
        e.IsReparse && e.ReparseTag != 0 && e.ReparseTag != Native.IO_REPARSE_TAG_WOF;
}
