namespace SteamLZXTray;

/// <summary>What a migration asks the engine to do to files other than state.json.</summary>
internal readonly record struct MigrationEffects(bool Applied, bool ResetGameLog, bool ResetSkipList, bool CatchUp);

/// <summary>
/// The version-gated data migration registry (<see cref="RunState.DataBaseline"/> is the version a file was last written at).
///
/// RULE: a migration resets ONLY what is truly needed: state that an older build actually got wrong. Never a blanket
/// wipe. Every reset below carries the reason it is needed, and a new step must do the same (what did the old build
/// get wrong, and why does that item need resetting?). Settings, the Exclusion list's checked set and other
/// preferences are never touched by a migration, nor is anything the older build recorded correctly.
/// </summary>
internal static class StateMigrations
{
    /// <summary>Current data baseline. Bump it only together with a new, justified step in <see cref="Apply"/>.</summary>
    public const int Current = 2;

    /// <summary>Runs every step the file has not had yet. Returns what else (game log, skip list, catch-up) the engine must do.</summary>
    public static MigrationEffects Apply(RunState s, IEnumerable<string> checkedKeys)
    {
        if (s.DataBaseline >= Current) return default;
        MigrationEffects effects = default;
        if (s.DataBaseline < 1) effects = Baseline1(s, checkedKeys);
        // Only installs that already survived baseline 1. A pre-baseline file is about to full-scan, which walks the new content itself.
        else if (s.DataBaseline < 2) effects = effects with { CatchUp = true };
        s.DataBaseline = Current;
        return effects with { Applied = true };
    }

    /// <summary>
    /// Baseline 1 (2026.11.28.11). Builds before it could not see WOF compression: the filter hides the reparse tag,
    /// so a re-walk re-ran SET on already compressed files and counted them as new savings, a finished decompress
    /// could be a 0-file no-op, and walks were recorded as complete on that basis. Then an immediate full scan runs.
    /// </summary>
    private static MigrationEffects Baseline1(RunState s, IEnumerable<string> checkedKeys)
    {
        // Wrong: lifetime and per-game saved figures were inflated (logical size minus allocation, no "before"). Reset.
        s.GameSavings.Clear();

        // Wrong: Complete could be set after a decompress that found nothing (tag hidden); the stuck warning came from
        // the same faulty detection. Reset both, and put every checked game back on Pending so each one is re-verified
        // with the real WOF query. The checked set itself (settings.json) is the user's choice and is kept.
        s.CompletedDecompressKeys.Clear();
        s.PendingGameListActions.Clear();
        foreach (var k in AppSettings.NormalizeKeys(checkedKeys.ToList()))
            s.SetPendingDecompress(k);
        s.DecompressStuck = false;

        // Wrong: the legacy no-snapshot reset flag only existed to work around the same detection gap.
        s.IgnoreGameLogForPass = false;

        // Subsumed, not wrong: the immediate full scan walks every game from scratch, so a half-done pass (and its
        // snapshot and counters) and queued update triggers would only repeat or contradict it. LastKnownSteamState
        // is kept: it was recorded correctly and clearing it would re-trigger every game.
        s.ActiveRun = RunKind.None;
        s.RunStartedUtc = null;
        s.CurrentUnitKey = null;
        s.LastCompletedRelPath = null;
        s.CurrentUnitIncomplete = false;
        s.TriggeredUnitKeys.Clear();
        s.PendingTriggerKeys.Clear();
        s.PassStartSnapshot.Clear();
        s.HasPassStartSnapshot = false;
        s.RunBytesSaved = 0;
        s.RunFilesProcessed = 0;
        s.RunFilesCompressed = 0;
        s.FullScanActive = false;
        s.RunFullScanNow = true;

        // Outside state.json (the engine acts on these flags):
        //  - game log: finished-game records were written after walks run under the old detection, so scheduled passes
        //    would skip games on that basis (games that were never really verified).
        //  - skip list: its entries (NotBeneficial/Failed) were produced by the same flawed walks, including the
        //    reset pass that cleared and refilled it; stale entries would hide files from the full scan.
        return new MigrationEffects(Applied: true, ResetGameLog: true, ResetSkipList: true, CatchUp: false);
    }

    // Baseline 2 is not a reset. Builds through 2026.12.04.06 walked only steamapps\common, and only when
    // StateFlags was exactly 4, so shared installs, soundtracks and workshop were never finished. The game log
    // for folders those builds did walk is still right and is kept. Apply sets CatchUp; the engine queues the
    // leftovers and marks sibling app ids complete. It does not start a full scan or change the schedule.

    // No baseline 3. v2026.12.04.08 hid idle apps whose StateFlags were still FullyInstalled but whose ACF
    // kept a stale StagingSize or TargetBuildID. It did not delete GameSavings, the game log, or exclusions:
    // those drop only when the ACF is gone (or a custom folder is). Discovery counts those apps again, and
    // the game log still marks them done, so they are not walked again.
}
