namespace SteamLZXTray;

/// <summary>Walking a unit's files, compressing them one at a time, and waiting for the PC to be idle in between.</summary>
internal sealed partial class Engine
{
    private DateTime _lastStateSave = DateTime.MinValue;

    /// <summary>Per-unit walk state.</summary>
    private sealed class WalkCtx
    {
        public WorkUnit Unit = null!;
        public long MinSize;
        public List<(string Full, string Rel, long Size)> InUse = new();
        public bool Aborted;
        /// <summary>Per-game tallies for the log: files seen, compressed now (verified), already WOF, skipped, unverified.</summary>
        public int Seen, CompressedNow, AlreadyCompressed, SkippedOther, Unverified;
    }

    private static List<string> UnitRoots(WorkUnit u) =>
        u.Roots.Count > 0 ? u.Roots : new List<string> { u.Root };

    /// <summary>Workshop content Steam is still writing. The install folder is not skipped.</summary>
    private static bool WorkshopRootBusy(WorkUnit u, string root)
    {
        if (u.Library == null || !u.WorkshopRoots.Any(r => r.Equals(root, StringComparison.OrdinalIgnoreCase))) return false;
        foreach (var app in u.Apps)
        {
            if (!InstallLayout.WorkshopContent(u.Library.SteamAppsDir, app.AppId).Equals(root, StringComparison.OrdinalIgnoreCase))
                continue;
            if (SteamGameState.IsWorkshopBusy(InstallLayout.ReadWorkshopFingerprint(app.ManifestPath, app.AppId)))
                return true;
        }
        return false;
    }

    private int _walkRootIndex;

    private static void ParseResume(string? resumeRel, out int rootIndex, out string? rel)
    {
        rootIndex = 0;
        rel = resumeRel;
        if (string.IsNullOrEmpty(resumeRel) || resumeRel[0] != '|') return;
        int bar = resumeRel.IndexOf('|', 1);
        if (bar > 1 && int.TryParse(resumeRel.AsSpan(1, bar - 1), out int n) && n >= 0)
        {
            rootIndex = n;
            rel = resumeRel[(bar + 1)..];
        }
    }

    private UnitResult WalkUnit(WorkUnit u, string? resumeRel)
    {
        var ctx = new WalkCtx { Unit = u, MinSize = Math.Max(0, Settings.MinFileSizeKB) * 1024L };
        var roots = UnitRoots(u);
        ParseResume(resumeRel, out int rootIndex, out string? resumeAt);
        if (rootIndex >= roots.Count) rootIndex = 0;
        if (ShouldPreemptCompression) return UnitResult.Aborted;
        for (int i = rootIndex; i < roots.Count; i++)
        {
            if (WorkshopRootBusy(u, roots[i]))
            {
                Log.Write($"{u.DisplayName}: workshop still downloading, left for when Steam finishes ({roots[i]}).");
                continue;
            }
            _walkRootIndex = i;
            string[]? resume = i == rootIndex && !string.IsNullOrEmpty(resumeAt) ? resumeAt.Split('\\') : null;
            WalkDir(ctx, roots[i], "", resume, 0);
            if (ctx.Aborted) return UnitResult.Aborted;
        }
        _walkRootIndex = 0;
        Log.Write($"{u.DisplayName}: {ctx.Seen:N0} files checked, {ctx.CompressedNow:N0} compressed now, {ctx.AlreadyCompressed:N0} already WOF-compressed (skipped), {ctx.SkippedOther:N0} skipped (small/skip list/special)"
                  + (ctx.Unverified > 0 ? $", {ctx.Unverified:N0} not verified" : "") + ".");
        if (LibraryDiscovery.IsUnitExcluded(Settings, u))
            return UnitResult.Incomplete; // guard applied; do not treat as compression-complete

        // One more try for files that were in use during this pass.
        if (ctx.InUse.Count > 0)
        {
            var retry = ctx.InUse.ToList();
            ctx.InUse.Clear();
            bool allDone = true;
            foreach (var (full, rel, size) in retry)
            {
                if (ShouldPreemptCompression) return UnitResult.Aborted;
                if (LibraryDiscovery.IsUnitExcluded(Settings, u))
                {
                    if (!HandleExcludedQueueFile(u, full, rel, entry: null)) return UnitResult.Aborted;
                    continue;
                }
                if (!WaitForIdle(u)) return UnitResult.Aborted;
                if (ShouldPreemptCompression) return UnitResult.Aborted;
                if (LibraryDiscovery.IsUnitExcluded(Settings, u))
                {
                    if (!HandleExcludedQueueFile(u, full, rel, entry: null)) return UnitResult.Aborted;
                    continue;
                }
                var r = FileOps.CompressLzx(full, size, out long saved, out _);
                if (r is CompressResult.Compressed or CompressResult.NotBeneficial)
                    _monitor.AddAttributedIo(size + Math.Max(0, size - saved));
                if (r == CompressResult.Compressed) { AddSaved(saved); ctx.CompressedNow++; }
                else if (r == CompressResult.AlreadyCompressed) ctx.AlreadyCompressed++;
                else if (r is CompressResult.InUse or CompressResult.Retryable) allDone = false;
                else if (r is CompressResult.NotBeneficial or CompressResult.Failed)
                    TrySkipList(full, rel, r.ToString());
            }
            if (!allDone) return UnitResult.Incomplete;
            lock (_lock) _state.CurrentUnitIncomplete = false;
        }
        lock (_lock) return _state.CurrentUnitIncomplete ? UnitResult.Incomplete : UnitResult.Completed;
    }

    private void WalkDir(WalkCtx ctx, string full, string rel, string[]? resume, int depth)
    {
        var entries = FileOps.List(full, out int err);
        if (err != 0)
        {
            Log.Write($"Cannot list {full} (Win32 {err})");
            return;
        }
        foreach (var e in entries)
        {
            if (ctx.Aborted || ShouldAbort || ShouldPreemptCompression)
            {
                ctx.Aborted = true;
                return;
            }
            string childFull = Path.Combine(full, e.Name);
            string childRel = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;

            if (resume != null && depth < resume.Length)
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(e.Name, resume[depth]);
                if (cmp < 0) continue;                    // already handled before the interruption
                if (cmp == 0)
                {
                    if (e.IsDirectory && depth < resume.Length - 1)
                    {
                        if (!e.IsReparse && ctx.Unit.Recursive) WalkDir(ctx, childFull, childRel, resume, depth + 1);
                    }
                    resume = null;                         // the last completed file itself, or its subtree finished
                    continue;
                }
                resume = null;                             // past the resume point
            }

            if (e.IsDirectory)
            {
                if (e.IsReparse || !ctx.Unit.Recursive) continue; // never follow junctions/symlinks
                WalkDir(ctx, childFull, childRel, null, depth + 1);
            }
            else
            {
                if (!ProcessFile(ctx, childFull, childRel, e))
                {
                    ctx.Aborted = true;
                    return;
                }
            }
        }
    }


    /// <summary>
    /// Per-item guard for a file in a checked (excluded) game: decompress it if it is WOF-compressed,
    /// otherwise skip it. Never compress. The walk continues so stale queue entries stay safe.
    /// Returns false if the walk must stop at this file boundary.
    /// </summary>
    private bool ProcessExcludedFile(WalkCtx ctx, string full, string rel, in FileEntry e)
    {
        if (!IsNonWofReparseFile(e))
        {
            if (!WaitUnlessPaused()) return false;
            if (!LibraryDiscovery.IsUnitExcluded(Settings, ctx.Unit))
                return ProcessFile(ctx, full, rel, e);
            lock (_lock) { _curFile = rel; _state.RunFilesProcessed++; }
            EnterDecompressPriority();
            try
            {
                var r = FileOps.DecompressWof(full, out string detail);
                if (r == DecompressResult.Removed) _monitor.AddAttributedIo(e.Size);
                if (r is DecompressResult.InUse or DecompressResult.Retryable)
                    ctx.InUse.Add((full, rel, e.Size));
                else if (r is DecompressResult.Failed)
                    Log.Write($"Decompress failed: {rel} ({detail})");
            }
            finally { LeaveDecompressPriority(); }
        }
        else
            lock (_lock) { _curFile = rel; _state.RunFilesProcessed++; }
        Advance(rel, false);
        return true;
    }

    /// <summary>Same guard when we only have a path (in-use retry). Returns false if the walk must stop.</summary>
    private bool HandleExcludedQueueFile(WorkUnit u, string full, string rel, FileEntry? entry)
    {
        bool skip = entry != null ? IsNonWofReparseFile(entry.Value) : false;
        if (!skip)
        {
            if (!WaitUnlessPaused()) return false;
            if (!LibraryDiscovery.IsUnitExcluded(Settings, u)) return true;
            lock (_lock) _curFile = rel;
            EnterDecompressPriority();
            try
            {
                var r = FileOps.DecompressWof(full, out string detail);
                if (r is DecompressResult.Failed)
                    Log.Write($"Decompress failed: {rel} ({detail})");
            }
            finally { LeaveDecompressPriority(); }
        }
        Advance(rel, false);
        return true;
    }

    /// <summary>Tally a file the walk passed over and record progress.</summary>
    private bool Skipped(string rel, ref int counter)
    {
        counter++;
        Advance(rel, false);
        return true;
    }

    private bool ProcessFile(WalkCtx ctx, string full, string rel, in FileEntry e)
    {
        if (LibraryDiscovery.IsUnitExcluded(Settings, ctx.Unit))
            return ProcessExcludedFile(ctx, full, rel, e);
        if (!WaitForIdle(ctx.Unit)) return false;
        if (ShouldPreemptCompression) return false;
        if (LibraryDiscovery.IsUnitExcluded(Settings, ctx.Unit))
            return ProcessExcludedFile(ctx, full, rel, e);
        lock (_lock) { _curFile = rel; _state.RunFilesProcessed++; }
        ctx.Seen++;

        bool skipListed = _skip.ShouldSkip(full, e.Size, e.MtimeTicks);
        bool wofListing = FileOps.IsWofCompressed(e);
        // The listing tag is normally hidden by the WOF filter, so most files take the real query below.
        // Sparse holes are not decided from GetCompressedFileSize. CompressLzx asks
        // FSCTL_QUERY_ALLOCATED_RANGES on the exclusive handle.
        bool obviousSkip = e.Size < ctx.MinSize || e.IsReparse || (e.Attributes & FileWalk.HardSkip) != 0 || skipListed;
        bool wof = wofListing;
        if (!obviousSkip && !wof)
            wof = WofInfo.IsBacked(FileOps.QueryWof(full, out _));
        switch (FileWalk.Classify(e.Attributes, e.Size, ctx.MinSize, e.IsReparse, e.ReparseTag, skipListed, wof))
        {
            case FileWalkKind.AlreadyCompressed: return Skipped(rel, ref ctx.AlreadyCompressed);
            case FileWalkKind.Skip: return Skipped(rel, ref ctx.SkippedOther);
        }

        // Last check immediately before the kernel call: a box checked during WaitForIdle must not compress.
        if (LibraryDiscovery.IsUnitExcluded(Settings, ctx.Unit))
            return ProcessExcludedFile(ctx, full, rel, e);
        var r = FileOps.CompressLzx(full, e.Size, out long saved, out string detail);
        if (r is CompressResult.Compressed or CompressResult.NotBeneficial)
            _monitor.AddAttributedIo(e.Size + Math.Max(0, e.Size - saved));
        switch (r)
        {
            case CompressResult.Compressed:
                AddSaved(saved);
                ctx.CompressedNow++;
                break;
            case CompressResult.AlreadyCompressed:
                ctx.AlreadyCompressed++;
                break;
            case CompressResult.Unverified:
                ctx.Unverified++;
                Log.Write($"Not counted as compressed {rel}: {detail}");
                break;
            case CompressResult.InUse:
            case CompressResult.Retryable:
                if (r == CompressResult.Retryable) Log.Write($"Will retry {rel}: {detail}");
                ctx.InUse.Add((full, rel, e.Size));
                lock (_lock) _state.CurrentUnitIncomplete = true;
                Advance(rel, true);
                return true;
            case CompressResult.Skipped:
                // Hole, or the allocated-range query failed. Not skip-listed: a later pass can try again.
                return Skipped(rel, ref ctx.SkippedOther);
            case CompressResult.NotBeneficial:
            case CompressResult.Failed:
                ctx.SkippedOther++;
                _skip.Add(full, e.Size, e.MtimeTicks, r + ": " + detail);
                if (r == CompressResult.Failed) Log.Write($"Skip-listed {rel}: {detail}");
                break;
        }
        Advance(rel, r == CompressResult.Compressed);
        return true;
    }

    private void TrySkipList(string full, string rel, string reason)
    {
        try
        {
            var fi = new FileInfo(full);
            if (fi.Exists) _skip.Add(full, fi.Length, fi.LastWriteTimeUtc.ToFileTimeUtc(), reason);
        }
        catch (Exception ex) { Log.Write($"Skip-list add failed for {rel}: {ex.Message}"); }
    }

    private void AddSaved(long saved)
    {
        lock (_lock)
        {
            _state.RunFilesCompressed++;
            _state.RunBytesSaved += saved;
            AddGameSaved(saved);
        }
    }

    /// <summary>Record progress; persist at most every 2 s (or immediately when forced).</summary>
    private void Advance(string rel, bool force)
    {
        lock (_lock)
        {
            _state.LastCompletedRelPath = _walkRootIndex <= 0 ? rel : "|" + _walkRootIndex + "|" + rel;
            if (force || (DateTime.UtcNow - _lastStateSave).TotalSeconds >= 2)
            {
                _state.Save();
                _lastStateSave = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// Exclusion-list decompression: start immediately (no CPU, drive, or foreground-game wait).
    /// An explicit user Pause still pauses. Returns false if the app is stopping.
    /// </summary>
    private bool WaitUnlessPaused()
    {
        while (true)
        {
            if (Halting) return false;
            if (!_paused)
            {
                SetPhase(Phase.Working, "");
                return true;
            }
            if (CurrentWaitReason != "Paused") Log.Write("Waiting: Paused");
            lock (_lock) _state.Save();
            SetPhase(Phase.Paused, "Paused");
            _wake.WaitOne(1000);
        }
    }

    /// <summary>Blocks until conditions allow work. Returns false if the run must stop.</summary>
    private bool WaitForIdle(WorkUnit u, bool abortOnManualRequest = true)
    {
        int goodStreak = 0;
        bool waited = false;
        while (true)
        {
            if (Halting || (abortOnManualRequest && _manualRequested)) return false;
            if (abortOnManualRequest && ShouldPreemptCompression) return false;
            AppSettings s = Settings;
            string reason = "";
            if (_paused) reason = "Paused";
            // Locked session or screensaver: the PC isn't in use, so skip the CPU and drive checks and just run
            // (our own background/idle CPU and I/O priority still apply).
            else if (_monitor.LockedOrScreensaver)
            {
                SetPhase(Phase.Working, "");
                return true;
            }
            else if (_monitor.GameReason is { Length: > 0 } game) reason = game;
            else if (_monitor.OtherCpuSmoothed > s.CpuThresholdPercent) reason = $"CPU busy ({_monitor.OtherCpuSmoothed:0}%)";
            else
            {
                double d = _monitor.OtherDiskBytesPerSec(u.Library.VolumeRoot);
                if (d >= 0 && d > s.DriveThresholdMBps * 1048576.0) reason = $"Drive busy ({d / 1048576.0:0.0} MB/s other I/O)";
            }

            if (reason.Length == 0)
            {
                // After a wait, require ~5 s of continuous good conditions before resuming.
                if (!waited || ++goodStreak >= 5)
                {
                    SetPhase(Phase.Working, "");
                    return true;
                }
            }
            else
            {
                if (!waited || ReasonCategory(reason) != ReasonCategory(CurrentWaitReason)) Log.Write("Waiting: " + reason);
                if (!waited) lock (_lock) _state.Save(); // keep position durable while we sit
                waited = true;
                goodStreak = 0;
                SetPhase(_paused ? Phase.Paused : Phase.Waiting, reason);
            }
            _wake.WaitOne(1000);
        }
    }

    /// <summary>Wait reason without its live numbers ("CPU busy (63%)" -> "CPU busy"), so a changing value doesn't re-log.</summary>
    private static string ReasonCategory(string reason)
    {
        int i = reason.IndexOf(" (", StringComparison.Ordinal);
        return i > 0 ? reason[..i] : reason;
    }
}
