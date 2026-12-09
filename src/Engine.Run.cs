using System.Runtime.InteropServices;

namespace SteamLZXTray;

/// <summary>Worker loop, schedule, pass lifecycle (start, run, legacy reset, finish) and completion tracking.</summary>
internal sealed partial class Engine
{
    private static void ApplyLowPriority()
    {
        IntPtr t = Native.GetCurrentThread();
        bool bg = Native.SetThreadPriority(t, Native.THREAD_MODE_BACKGROUND_BEGIN); // very low I/O + low memory priority
        bool idle = Native.SetThreadPriority(t, Native.THREAD_PRIORITY_IDLE);
        var eco = new Native.THREAD_POWER_THROTTLING_STATE
        {
            Version = Native.THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Native.THREAD_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = Native.THREAD_POWER_THROTTLING_EXECUTION_SPEED,
        };
        bool ecoOk = Native.SetThreadInformation(t, Native.ThreadPowerThrottling, ref eco, Marshal.SizeOf<Native.THREAD_POWER_THROTTLING_STATE>());
        int ioPrio = Native.IoPriorityVeryLow;
        int nt = Native.NtSetInformationProcess(Native.GetCurrentProcess(), Native.ProcessIoPriority, ref ioPrio, sizeof(int));
        Log.Write($"Worker priority: background-mode={bg}, idle-priority={idle}, EcoQoS={ecoOk}, process I/O VeryLow NTSTATUS=0x{nt:X8}");
    }

    /// <summary>
    /// Normal CPU and I/O priority for Exclusion-list decompression, so a checked game can be unpacked quickly.
    /// Call <see cref="ApplyLowPriority"/> when returning to compression.
    /// </summary>
    private static void ApplyBoostedPriority()
    {
        IntPtr t = Native.GetCurrentThread();
        bool bgEnd = Native.SetThreadPriority(t, Native.THREAD_MODE_BACKGROUND_END);
        bool normal = Native.SetThreadPriority(t, Native.THREAD_PRIORITY_NORMAL);
        var eco = new Native.THREAD_POWER_THROTTLING_STATE
        {
            Version = Native.THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Native.THREAD_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0, // turn EcoQoS off
        };
        bool ecoOff = Native.SetThreadInformation(t, Native.ThreadPowerThrottling, ref eco, Marshal.SizeOf<Native.THREAD_POWER_THROTTLING_STATE>());
        int ioPrio = Native.IoPriorityNormal;
        int nt = Native.NtSetInformationProcess(Native.GetCurrentProcess(), Native.ProcessIoPriority, ref ioPrio, sizeof(int));
        Log.Write($"Worker priority (decompress): background-mode-end={bgEnd}, normal-priority={normal}, EcoQoS-off={ecoOff}, process I/O Normal NTSTATUS=0x{nt:X8}");
    }

    private int _decompressPriorityDepth;
    /// <summary>The "still updating" line is logged once per hold, not every 30 s.</summary>
    private bool _loggedSteamHold;

    private static bool SameKeys(List<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!a[i].Equals(b[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private void EnterDecompressPriority()
    {
        if (System.Threading.Interlocked.Increment(ref _decompressPriorityDepth) == 1)
            ApplyBoostedPriority();
    }

    private void LeaveDecompressPriority()
    {
        if (System.Threading.Interlocked.Decrement(ref _decompressPriorityDepth) == 0)
            ApplyLowPriority();
    }

    private void WorkerMain()
    {
        ApplyLowPriority();
        // A handoff resumed at startup, or data from a newer version, holds the engine before it starts: nothing runs first.
        if (MustPark) Park();
        if (_stop) return;
        Thread.Sleep(3000); // let library discovery + sampler warm up
        // Always run the same ACF compare as the end-of-pass scan (last-known state, and the pass-start snapshot
        // if a pass is resuming), so games installed or updated while the app was closed are queued immediately.
        // This is the only startup scan; it is not skipped when a pass will resume, and it is not followed by a second scan.
        RunGuarded("Startup ACF scan", () => ScanSteamManifests("Startup", allowDuringPass: true));
        // Games with no measured figure yet (after the baseline upgrade, a new game) get measured once. A pass in
        // progress or a requested full scan measures its own games.
        if (_state.ActiveRun == RunKind.None && !_state.RunFullScanNow)
            RunGuarded("Measure saved space", () => MeasureMissingSavings());
        while (!_stop)
        {
            try
            {
                // Update handoff or newer data: the walk stopped at a file boundary; wait here.
                if (MustPark)
                {
                    Park();
                    continue;
                }

                // Exclusion list desired-state work (decompress first, then compress-verify) beats any pass.
                if (HasPendingGameListWork)
                {
                    ProcessGameListQueue();
                    if (HasPendingGameListWork && !Halting)
                    {
                        SetPhase(_paused ? Phase.Paused : Phase.Waiting, "Waiting to finish Exclusion list changes");
                        _wake.WaitOne(TimeSpan.FromSeconds(30));
                    }
                    continue;
                }

                if (_manualRequested)
                {
                    _manualRequested = false;
                    StartRun(RunKind.Manual, null);
                }
                else if (_state.ActiveRun == RunKind.None)
                {
                    List<string> pending;
                    Dictionary<string, SteamGameState>? known = null;
                    lock (_lock)
                    {
                        pending = _state.PendingTriggerKeys.ToList();
                        if (_state.HasLastKnownSteamState)
                            known = new Dictionary<string, SteamGameState>(_state.LastKnownSteamState, StringComparer.OrdinalIgnoreCase);
                    }
                    if (pending.Count > 0)
                    {
                        Dictionary<string, SteamGameState>? snap = null;
                        try { snap = CaptureSteamSnapshot(Settings); }
                        catch (Exception ex) { Log.Write("Could not read Steam manifests before a queued walk: " + ex.Message); }

                        // A start key stays queued until the walk finishes. Drop and excluded keys leave.
                        // A key queued while the manifests were being read was not decided and stays too.
                        var part = SteamUpdateQueue.PartitionTriggered(pending, snap, known, key => Settings.IsGameExcluded(key));
                        lock (_lock)
                        {
                            var decided = new HashSet<string>(pending, StringComparer.OrdinalIgnoreCase);
                            var stay = new HashSet<string>(part.Kept, StringComparer.OrdinalIgnoreCase);
                            var kept = new List<string>();
                            foreach (var k in _state.PendingTriggerKeys)
                                if (!decided.Contains(k) || stay.Contains(k)) kept.Add(k);
                            if (!SameKeys(kept, _state.PendingTriggerKeys))
                            {
                                _state.PendingTriggerKeys = kept;
                                _state.Save();
                            }
                        }

                        if (part.Ready.Count > 0)
                        {
                            _loggedSteamHold = false;
                            StartRun(RunKind.Triggered, part.Ready);
                        }
                        else if (_state.RunFullScanNow || ScheduleDue())
                            StartRun(RunKind.Scheduled, null);
                        else if (part.Hold.Count > 0)
                        {
                            if (WalkReadyWorkshop()) continue;
                            if (!_loggedSteamHold)
                            {
                                Log.Write($"Queued Steam update still in progress ({part.Hold.Count} game(s)); waiting for the manifest to settle.");
                                _loggedSteamHold = true;
                            }
                            SetPhase(Phase.Waiting, "Waiting for Steam to finish updating");
                            _wake.WaitOne(TimeSpan.FromSeconds(30));
                            continue;
                        }
                    }
                    else if (_state.RunFullScanNow || ScheduleDue()) StartRun(RunKind.Scheduled, null);
                }

                if (_state.ActiveRun != RunKind.None) ExecuteRun();
                else if (!WalkReadyWorkshop())
                {
                    SetPhase(Phase.Idle, "");
                    _wake.WaitOne(TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception ex)
            {
                Log.Write("Worker error: " + ex);
                _wake.WaitOne(TimeSpan.FromSeconds(30));
            }
        }
    }

    private void StartRun(RunKind kind, List<string>? keys)
    {
        var snapshot = CaptureSteamSnapshot(Settings);
        lock (_lock)
        {
            _state.ActiveRun = kind;
            _state.RunStartedUtc = DateTime.UtcNow;
            _state.CurrentUnitKey = null;
            _state.LastCompletedRelPath = null;
            _state.CurrentUnitIncomplete = false;
            _state.TriggeredUnitKeys = keys ?? new List<string>();
            _state.RunBytesSaved = 0;
            _state.RunFilesProcessed = 0;
            _state.RunFilesCompressed = 0;
            _state.PassStartSnapshot = snapshot;
            _state.HasPassStartSnapshot = true;
            _state.IgnoreGameLogForPass = false;
            // A scheduled (daily) pass becomes a full scan when 7 or more days have passed since the last one
            // (America/Chicago dates), or right after the baseline upgrade.
            _state.FullScanActive = kind == RunKind.Scheduled
                && (_state.RunFullScanNow || SavingsMath.FullScanDue(_state.LastFullScanDate, SavingsMath.ChicagoToday(DateTime.UtcNow)));
            // Only a scheduled pass consumes the "full scan next" request. A queued-game (triggered) pass used to clear it,
            // silently dropping the post-upgrade full scan.
            if (kind == RunKind.Scheduled) { _state.RunFullScanNow = false; _state.LastScheduledRunUtc = DateTime.UtcNow; }
            _state.Save();
        }
        Log.Write($"{kind} run started" + (keys != null ? $" ({keys.Count} queued game(s))" : "") + (_state.FullScanActive ? " as a FULL SCAN (every file of every game; game-log shortcuts ignored; saved space re-measured)" : "") + ".");
        Log.Write($"Pass snapshot: {snapshot.Count} game(s).");
    }

    private bool ScheduleDue()
    {
        AppSettings s = Settings;
        DateTime now = DateTime.Now;
        DateTime? last = _state.LastScheduledRunUtc?.ToLocalTime();
        switch (s.ScheduleMode)
        {
            case ScheduleMode.Daily:
                TimeSpan tod = s.DailyTimeOfDay();
                // Most recent scheduled occurrence <= now (today's, or yesterday's if today's time hasn't come).
                // A time missed while the app was off starts one pass on next launch, never more than one.
                DateTime occurrence = now.Date + tod;
                if (occurrence > now) occurrence = occurrence.AddDays(-1);
                return last == null || last < occurrence;
            case ScheduleMode.Interval:
                return last == null || now - last.Value >= TimeSpan.FromHours(Math.Max(1, s.IntervalHours));
            default:
                return false;
        }
    }

    /// <summary>Caller holds _lock (reads _settings directly).</summary>
    private string NextScheduleText()
    {
        var s = _settings;
        DateTime? last = _state.LastScheduledRunUtc?.ToLocalTime();
        switch (s.ScheduleMode)
        {
            case ScheduleMode.Daily:
                DateTime at = DateTime.Now.Date + s.DailyTimeOfDay();
                if (last != null && last >= at) at = at.AddDays(1);
                return at.ToString("ddd HH:mm");
            case ScheduleMode.Interval:
                return last == null ? "now" : last.Value.AddHours(Math.Max(1, s.IntervalHours)).ToString("ddd HH:mm");
            default:
                return "manual only";
        }
    }

    private enum UnitResult { Completed, Incomplete, Aborted }

    private bool ShouldAbort => Halting || _manualRequested;

    private void ExecuteRun()
    {
        if (!_state.HasPassStartSnapshot)
            RestartPassWithoutSnapshot();

        var settings = Settings;
        var libs = LibraryDiscovery.Discover(settings);
        var units = LibraryDiscovery.BuildUnits(libs);
        LibraryDiscovery.ApplyExclusionCounts(libs, units, settings);
        PruneExclusions(libs, settings);
        AlignSharedExclusions(libs, settings);
        PruneSavings(libs, units, settings);
        _monitor.SetGameRoots(libs.SelectMany(LibraryDiscovery.MonitorRoots));
        foreach (var l in libs.Where(l => l.Supported)) _monitor.WatchDrive(l.VolumeRoot);
        lock (_lock)
        {
            AssignLibraryCounts(libs, units, settings);
            _libraries = libs;
        }
        LibrariesChanged?.Invoke();

        RunKind kind = _state.ActiveRun;
        var discovered = units;
        if (kind == RunKind.Triggered)
        {
            // Keep every queued key, including one whose update is pending, so a resume cursor still
            // lands. GateWalk skips that unit and leaves the key queued. Dropping it here used to make
            // the cursor "no longer exist" and the run start over.
            var set = new HashSet<string>(_state.TriggeredUnitKeys, StringComparer.OrdinalIgnoreCase);
            units = units.Where(u => set.Contains(u.Key) || u.AppKeys.Any(set.Contains)).ToList();
        }
        else
            units = units.Where(u => SteamUpdateQueue.IncludeInPass(u.Apps)).ToList();

        int start = 0;
        string? resumeRel = null;
        if (_state.CurrentUnitKey != null)
        {
            int idx = units.FindIndex(u => u.Key.Equals(_state.CurrentUnitKey, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                // Stay in the queued unit, even if it is now checked. Each remaining file is guarded:
                // decompress if compressed, otherwise skip; never compress.
                if (LibraryDiscovery.IsUnitExcluded(settings, units[idx]))
                    Log.Write($"Resume position is inside {units[idx].DisplayName}, which is now excluded; remaining files will be decompressed or skipped, never compressed.");
                start = idx;
                resumeRel = _state.LastCompletedRelPath;
            }
            else if (settings.IsGameExcluded(_state.CurrentUnitKey))
            {
                Log.Write($"Resume unit '{_state.CurrentUnitKey}' is excluded and no longer in this walk list; continuing after it.");
                start = units.Count;
                resumeRel = null;
            }
            else if (ContinueAfterFilteredResume(discovered, units, out start))
                resumeRel = null;
            else Log.Write($"Resume unit '{_state.CurrentUnitKey}' no longer exists; starting from the beginning.");
        }

        for (int i = start; i < units.Count; i++)
        {
            if (ShouldAbort || ShouldPreemptCompression) return;
            var u = units[i];
            bool resuming = i == start && resumeRel != null;
            // New scheduled/manual work skips checked games. Items already in this pass's queue
            // (resume position or a triggered key) are still walked; the per-file guard keeps that safe.
            if (LibraryDiscovery.IsUnitExcluded(settings, u) && !resuming && kind != RunKind.Triggered)
            {
                resumeRel = null;
                continue;
            }

            // The batch was built from the manifests at pass start. Re-read before this unit walks:
            // a game that flipped to queued or in progress is skipped and left on the trigger queue.
            if (DeferIfUpdatePending(u))
            {
                resumeRel = null;
                continue;
            }

            // Triggered runs walk every queued game, even if the buildid in the game log already matches
            // (a verify/repair can rewrite files uncompressed without changing buildid).
            if (kind == RunKind.Scheduled && !_state.IgnoreGameLogForPass && !_state.FullScanActive && !resuming && IsUnitCompleteVerified(u))
                continue;

            lock (_lock)
            {
                _state.CurrentUnitKey = u.Key;
                if (!resuming) { _state.LastCompletedRelPath = null; _state.CurrentUnitIncomplete = false; }
                _state.Save();
                _curLib = u.Library.Path;
                _curGame = u.DisplayName;
                _curFile = "";
                _curVolume = u.Library.VolumeRoot;
            }
            _lastStateSave = DateTime.UtcNow;
            Log.Write($"Walking {u.DisplayName} ({u.Root})" + (resuming ? $" - resuming after {resumeRel}" : ""));

            var result = WalkUnit(u, resuming ? resumeRel : null);
            if (result == UnitResult.Aborted)
            {
                lock (_lock) _state.Save();
                return;
            }
            if (LibraryDiscovery.IsUnitExcluded(Settings, u))
            {
                // Walked only to apply the excluded-file guard; never record as compression-complete.
                if (!GroupDecompressPending(u)) ClearGroupSavings(u);
                continue;
            }
            // Re-measure the whole game from the real sizes, so a Steam update that replaced compressed files,
            // or any earlier miscount, is corrected for this game.
            if (!MeasureAndRecord(u))
            {
                lock (_lock) _state.Save();
                return;
            }
            if (result == UnitResult.Completed) MarkUnitComplete(u);
            else Log.Write($"{u.DisplayName}: some files were in use; will retry next pass.");
        }

        // Games the pass skipped (already complete in the game log) but that have no figure yet.
        MeasureMissingSavings(units);
        if (ShouldAbort) return;

        // A started key with no install cannot finish. Drop it so the next sort does not start an empty run.
        if (kind == RunKind.Triggered)
            ReleaseUnwalkableTriggerKeys(discovered);

        ScanAfterPass();

        FinishPass(kind);
        // Refresh completion counts for the UI (watchers stay on during the pass and are re-bound here).
        RefreshLibraries();
        // Re-check ACFs after the end-of-pass scan. Logs only when something is queued.
        RunGuarded("Post-pass ACF scan", () => ScanSteamManifests("Post-pass", quietIfUnchanged: true));
    }

    /// <summary>
    /// A triggered key that matched no unit (the install is gone) is removed so the next sort does not start an empty run.
    /// Deferred, incomplete and completed units are still in <paramref name="discovered"/> and are left to those paths.
    /// </summary>
    private void ReleaseUnwalkableTriggerKeys(List<WorkUnit> discovered)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in discovered)
        {
            seen.Add(u.Key);
            foreach (var k in u.AppKeys) seen.Add(k);
        }
        bool changed;
        lock (_lock)
        {
            changed = false;
            foreach (var k in _state.TriggeredUnitKeys)
                if (!seen.Contains(k) && SteamUpdateQueue.RemoveQueued(_state.PendingTriggerKeys, k))
                    changed = true;
            if (changed) _state.Save();
        }
        if (changed)
            Log.Write("Queued Steam update has no install to walk; removed it from the queue.");
    }

    /// <summary>Close out a completed pass: record a finished full scan, log the totals, return to idle.</summary>
    private void FinishPass(RunKind kind)
    {
        lock (_lock)
        {
            if (_state.FullScanActive)
            {
                _state.LastFullScanDate = SavingsMath.FormatDate(SavingsMath.ChicagoToday(DateTime.UtcNow));
                _state.FullScanActive = false;
                Log.Write($"Full scan finished; next one is due {SavingsMath.FormatDate(SavingsMath.NextFullScanDate(_state.LastFullScanDate))} or later (America/Chicago).");
            }
            Log.Write($"{kind} run finished: {_state.RunFilesProcessed} files checked, {_state.RunFilesCompressed} compressed, {Fmt.Bytes(_state.RunBytesSaved)} saved.");
            _state.ActiveRun = RunKind.None;
            _state.CurrentUnitKey = null;
            _state.LastCompletedRelPath = null;
            _state.TriggeredUnitKeys.Clear();
            _state.PassStartSnapshot.Clear();
            _state.HasPassStartSnapshot = false;
            _state.IgnoreGameLogForPass = false;
            _state.LastRunCompletedUtc = DateTime.UtcNow;
            _state.Save();
            _curLib = _curGame = _curFile = _curVolume = "";
        }
    }

    /// <summary>
    /// A resumed pass from an older build (or any state without a start snapshot) is fully reset once:
    /// skip list and this-pass counters/progress are cleared, a fresh snapshot is taken, and every
    /// game is walked again. The game log and per-game saved figures are kept; the game log is not used
    /// to skip games on this pass. Already-compressed files are still skipped quickly at the file level.
    /// The saved snapshot prevents this reset from running again after a later restart.
    /// </summary>
    private void RestartPassWithoutSnapshot()
    {
        Log.Write("Resuming a pass with no saved start snapshot; resetting this pass from scratch (skip list cleared, this-pass progress and shown completed counts cleared, game log kept but not used to skip games or to show completed counts) and taking a fresh snapshot.");
        _skip.Clear();
        var snapshot = CaptureSteamSnapshot(Settings);
        lock (_lock)
        {
            _state.CurrentUnitKey = null;
            _state.LastCompletedRelPath = null;
            _state.CurrentUnitIncomplete = false;
            _state.RunBytesSaved = 0;
            _state.RunFilesProcessed = 0;
            _state.RunFilesCompressed = 0;
            _state.RunStartedUtc = DateTime.UtcNow;
            _state.PassStartSnapshot = snapshot;
            _state.HasPassStartSnapshot = true;
            _state.IgnoreGameLogForPass = true;
            _state.Save();
        }
        Log.Write($"Pass snapshot: {snapshot.Count} game(s).");
    }

    // ------------------------------------------------------------------ completion tracking

    /// <summary>Caller holds _lock. One unit is one game, including a folder shared by several app ids.</summary>
    private void AssignLibraryCounts(List<LibraryInfo> libs, List<WorkUnit> units, AppSettings settings)
    {
        foreach (var lib in libs)
        {
            var counts = InstallStats.Counts(units.Where(u => u.Library == lib).Select(u =>
                new InstallStats.UnitCount(LibraryDiscovery.IsUnitExcluded(settings, u), IsCompletedForDisplay(u))));
            lib.ExcludedCount = counts.Excluded;
            lib.UnitCount = counts.Total;
            lib.CompletedCount = counts.Done;
        }
    }

    private bool GroupDecompressPending(WorkUnit u)
    {
        var keys = u.AppKeys.Count > 0 ? u.AppKeys : new List<string> { u.Key };
        lock (_lock) return keys.Any(k => _state.IsDecompressPending(k));
    }

    private void ClearGroupSavings(WorkUnit u)
    {
        var keys = u.AppKeys.Count > 0 ? u.AppKeys : new List<string> { u.Key };
        foreach (var k in keys)
            if (!_state.IsDecompressPending(k)) SetGameSavings(k, null);
    }

    /// <summary>
    /// Units that should show as done in the UI. A shared folder is one unit: every app id in it must be logged.
    /// During a legacy reset pass this is only games finished after the reset.
    /// Caller holds _lock.
    /// </summary>
    private bool IsCompletedForDisplay(WorkUnit u)
    {
        if (u.Apps.Count > 0)
        {
            foreach (var pair in AppPairs(u))
            {
                if (!SteamGameState.IsFullyInstalled(pair.App)) continue;
                if (!_gameLog.Steam.TryGetValue(pair.Key, out var e) || e.BuildId != pair.App.BuildId) return false;
                if (!RunState.CountsForDisplay(_state.IgnoreGameLogForPass || _state.FullScanActive, _state.RunStartedUtc, e.CompletedUtc))
                    return false;
            }
            return u.Apps.Any(a => SteamGameState.IsFullyInstalled(a));
        }
        if (!_gameLog.Folders.TryGetValue(u.Key, out var folder)) return false;
        return RunState.CountsForDisplay(_state.IgnoreGameLogForPass || _state.FullScanActive, _state.RunStartedUtc, folder.CompletedUtc);
    }

    private bool IsUnitCompleteVerified(WorkUnit u)
    {
        if (u.Apps.Count > 0)
        {
            if (u.Apps.All(a => !SteamGameState.IsFullyInstalled(a))) return true; // nothing ready to compress
            lock (_lock)
            {
                foreach (var pair in AppPairs(u))
                {
                    if (!SteamGameState.IsFullyInstalled(pair.App)) continue;
                    if (!_gameLog.Steam.TryGetValue(pair.Key, out var e) || e.BuildId != pair.App.BuildId) return false;
                }
            }
            return true;
        }
        FolderLogEntry? folder;
        lock (_lock) _gameLog.Folders.TryGetValue(u.Key, out folder);
        if (folder == null) return false;
        var (mt, count) = Signature(u);
        return mt == folder.LatestMtimeTicks && count == folder.FileCount;
    }

    private readonly record struct AppPair(AcfInfo App, string Key);

    private static IEnumerable<AppPair> AppPairs(WorkUnit u)
    {
        int n = Math.Min(u.Apps.Count, u.AppKeys.Count);
        for (int i = 0; i < n; i++) yield return new AppPair(u.Apps[i], u.AppKeys[i]);
    }

    /// <summary>
    /// The resume unit is still installed but was left out of this walk (a scheduled pass skips a queued
    /// update). Continue with the next unit that is still in the walk. Starting over would walk the
    /// games before it a second time. A pending unit is put back on the trigger queue.
    /// </summary>
    private bool ContinueAfterFilteredResume(List<WorkUnit> discovered, List<WorkUnit> walk, out int start)
    {
        start = 0;
        int was = discovered.FindIndex(u => u.Key.Equals(_state.CurrentUnitKey, StringComparison.OrdinalIgnoreCase));
        if (was < 0) return false;
        var later = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int n = was + 1; n < discovered.Count; n++) later.Add(discovered[n].Key);
        int next = walk.FindIndex(u => later.Contains(u.Key));
        start = next >= 0 ? next : walk.Count;
        var skipped = discovered[was];
        if (skipped.Apps.Any(a => SteamGameState.IsUpdatePending(a.StateFlags)))
        {
            lock (_lock)
            {
                if (SteamUpdateQueue.LeaveQueued(_state.PendingTriggerKeys, skipped.Key))
                    _state.Save();
            }
            Log.Write($"Resume unit '{skipped.DisplayName}' has an update pending; leaving it queued and continuing after it.");
        }
        else Log.Write($"Resume unit '{skipped.DisplayName}' is not in this walk; continuing after it.");
        return true;
    }

    /// <summary>
    /// Walk queued workshop items, each at steamapps\workshop\content\appid\itemid. Returns true when one finished.
    /// The game is not walked. A busy item stays queued. The flag off walks nothing.
    /// </summary>
    private bool WalkReadyWorkshop()
    {
        if (!Settings.CompressWorkshop) return false;
        List<string> keys;
        lock (_lock) keys = _state.PendingWorkshopKeys.ToList();
        if (keys.Count == 0) return false;
        bool walked = false;
        var libs = LibraryDiscovery.Discover(Settings);
        foreach (var key in keys)
        {
            if (ShouldAbort || !Settings.CompressWorkshop) return walked;
            if (!WorkshopQueue.TrySplitItemKey(key, out var appKey, out var itemId))
            {
                DropWorkshopKey(key);
                continue;
            }
            bool excluded;
            lock (_lock) excluded = _settings.IsGameExcluded(appKey);
            if (excluded)
            {
                DropWorkshopKey(key);
                continue;
            }
            string? libPath = AppSettings.SteamKeyLibraryPath(appKey);
            int bar = appKey.LastIndexOf('|');
            string appId = bar >= 0 ? appKey[(bar + 1)..] : "";
            var lib = libs.FirstOrDefault(l => l.Kind == LibraryKind.Steam && libPath != null && l.Path.Equals(libPath, StringComparison.OrdinalIgnoreCase));
            if (lib == null || !Directory.Exists(lib.SteamAppsDir)) continue;
            string acfPath = Path.Combine(lib.SteamAppsDir, "workshop", "appworkshop_" + appId + ".acf");
            string text;
            try { text = File.Exists(acfPath) ? File.ReadAllText(acfPath) : ""; }
            catch { continue; }
            bool downloads = WorkshopQueue.FolderHoldsFiles(WorkshopQueue.DownloadFolder(lib.SteamAppsDir, appId));
            bool temp = WorkshopQueue.FolderHoldsFiles(WorkshopQueue.TempFolder(lib.SteamAppsDir, appId));
            var view = WorkshopQueue.Parse(appKey, text, downloads, temp);
            if (view.Busy) continue;
            if (!view.Items.TryGetValue(itemId, out var manifest))
            {
                DropWorkshopItem(appKey, itemId, key);
                continue;
            }
            lock (_lock)
            {
                if (_state.WorkshopBaseline.TryGetValue(appKey, out var set)
                    && set.Items != null
                    && set.Items.TryGetValue(itemId, out var have)
                    && have == manifest)
                {
                    _state.PendingWorkshopKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
                    _state.Save();
                    continue;
                }
            }
            string folder = WorkshopQueue.ItemFolder(lib.SteamAppsDir, appId, itemId);
            if (!Directory.Exists(folder)) continue;
            var unit = new WorkUnit
            {
                Key = key,
                DisplayName = $"Workshop {appId}/{itemId}",
                Root = folder,
                Roots = new List<string> { folder },
                Library = lib,
            };
            SetPhase(Phase.Working, "");
            lock (_lock)
            {
                _curLib = lib.Path;
                _curGame = unit.DisplayName;
                _curFile = "";
                _curVolume = lib.VolumeRoot;
            }
            Log.Write($"Walking workshop item {itemId} for app {appId} ({folder}).");
            var result = WalkUnit(unit, null);
            if (result != UnitResult.Completed) return walked;
            lock (_lock)
            {
                WorkshopQueue.RememberItem(_state.WorkshopBaseline, appKey, itemId, manifest);
                _state.HasWorkshopBaseline = true;
                _state.PendingWorkshopKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
                _state.Save();
                _curGame = _curFile = "";
            }
            walked = true;
        }
        return walked;
    }

    private void DropWorkshopKey(string key)
    {
        lock (_lock)
        {
            if (_state.PendingWorkshopKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0)
                _state.Save();
        }
    }

    private void DropWorkshopItem(string appKey, string itemId, string key)
    {
        lock (_lock)
        {
            if (_state.WorkshopBaseline.TryGetValue(appKey, out var set) && set.Items != null)
                set.Items.Remove(itemId);
            _state.PendingWorkshopKeys.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
            _state.Save();
        }
    }

    /// <summary>Re-read each app manifest. A pending update is not walked; the key stays queued for when Steam finishes.</summary>
    private bool DeferIfUpdatePending(WorkUnit u)
    {
        if (u.Apps.Count == 0) return false;
        var fresh = new List<int>(u.Apps.Count);
        foreach (var app in u.Apps)
        {
            var now = AcfInfo.Read(app.ManifestPath);
            if (now != null) fresh.Add(now.StateFlags);
        }
        var gate = SteamUpdateQueue.GateWalk(fresh);
        if (gate.Walk) return false;
        if (gate.Requeue)
        {
            lock (_lock)
            {
                if (SteamUpdateQueue.LeaveQueued(_state.PendingTriggerKeys, u.Key))
                    _state.Save();
            }
            Log.Write($"{u.DisplayName}: Steam has an update queued or in progress; leaving it queued until the manifest settles.");
        }
        return true;
    }

    private void MarkUnitComplete(WorkUnit u)
    {
        if (u.Apps.Count > 0)
        {
            var ready = new List<(AcfInfo Now, string Key)>();
            var requeue = new List<string>();
            foreach (var pair in AppPairs(u))
            {
                var now = AcfInfo.Read(pair.App.ManifestPath);
                if (now == null || !SteamGameState.IsReadyToCompress(now) || now.BuildId != pair.App.BuildId)
                {
                    if (now != null && SteamGameState.IsUpdatePending(now.StateFlags))
                        requeue.Add(pair.Key);
                    Log.Write($"{pair.App.Name}: manifest changed during walk; not marking complete.");
                    continue;
                }
                ready.Add((now, pair.Key));
            }
            lock (_lock)
            {
                foreach (var key in requeue)
                    SteamUpdateQueue.LeaveQueued(_state.PendingTriggerKeys, key);
                bool was = IsCompletedForDisplay(u);
                foreach (var (now, key) in ready)
                {
                    string name = string.IsNullOrEmpty(now.Name) ? now.InstallDir : now.Name;
                    _gameLog.Steam[key] = new GameLogEntry { Name = name, BuildId = now.BuildId, Library = u.Library.Path, CompletedUtc = DateTime.UtcNow };
                    RecordProcessedSteamState(key, SteamGameState.FromAcf(now));
                }
                // The key stays through a partial walk. It leaves only once an app was recorded and none
                // of them still have an update pending (those were put back on the queue above).
                bool queueChanged = false;
                if (requeue.Count == 0 && ready.Count > 0)
                {
                    if (SteamUpdateQueue.RemoveQueued(_state.PendingTriggerKeys, u.Key)) queueChanged = true;
                    foreach (var appKey in u.AppKeys)
                        if (SteamUpdateQueue.RemoveQueued(_state.PendingTriggerKeys, appKey)) queueChanged = true;
                }
                if (ready.Count > 0) _gameLog.Save();
                if (requeue.Count > 0 || queueChanged) _state.Save();
                if (!was && IsCompletedForDisplay(u)) BumpCompleted(u);
            }
        }
        else
        {
            var (mt, count) = Signature(u);
            lock (_lock)
            {
                if (!IsCompletedForDisplay(u)) BumpCompleted(u);
                _gameLog.Folders[u.Key] = new FolderLogEntry { LatestMtimeTicks = mt, FileCount = count, CompletedUtc = DateTime.UtcNow };
                _gameLog.Save();
                if (SteamUpdateQueue.RemoveQueued(_state.PendingTriggerKeys, u.Key))
                    _state.Save();
            }
        }
        string shared = u.Apps.Count > 1 ? $" ({u.Apps.Count} apps, one folder)" : "";
        Log.Write($"{u.DisplayName}: complete{shared}.");
        LibrariesChanged?.Invoke(); // live refresh of the per-library and total counts
    }

    /// <summary>Caller holds _lock. Increments the completed count on the live library object shown in the UI.</summary>
    private void BumpCompleted(WorkUnit u)
    {
        var lib = _libraries.FirstOrDefault(l => ReferenceEquals(l, u.Library))
                  ?? _libraries.FirstOrDefault(l => l.Kind == u.Library.Kind && l.Path.Equals(u.Library.Path, StringComparison.OrdinalIgnoreCase));
        if (lib != null && lib.CompletedCount < lib.UnitCount) lib.CompletedCount++;
    }

    /// <summary>Quick signature: latest mtime (files and dirs) + file count.</summary>
    private static (long LatestMtimeTicks, long FileCount) Signature(WorkUnit u)
    {
        long latest = 0, count = 0;
        var stack = new Stack<string>();
        stack.Push(u.Root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (var e in FileOps.List(dir, out _))
            {
                if (e.IsDirectory)
                {
                    if (!u.Recursive || e.IsReparse) continue;
                    if (e.MtimeTicks > latest) latest = e.MtimeTicks;
                    stack.Push(Path.Combine(dir, e.Name));
                }
                else
                {
                    count++;
                    if (e.MtimeTicks > latest) latest = e.MtimeTicks;
                }
            }
        }
        return (latest, count);
    }

}
