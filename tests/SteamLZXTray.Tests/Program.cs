using System.Text.Json;
using SteamLZXTray;

// Aloft (1660080) was one of the games a startup resave of appworkshop queued as a whole-game walk.
const string AloftKey = @"c:\program files (x86)\steam|1660080";
const string AloftSteamApps = @"c:\program files (x86)\steam\steamapps";

// Minimal test runner (no NuGet): each check throws on failure; exit code = number of failures.
var tests = new (string Name, Action Body)[]
{
    ("RunState JSON property names are unchanged", RunStatePropertyNames),
    ("Pre-snapshot state.json loads as a legacy pass (one reset)", LegacyStateLoads),
    ("Current state.json keeps snapshot and last-known state (no reset)", CurrentStateLoads),
    ("RunState tolerates explicit nulls", RunStateNulls),
    ("RunState save/load round trip", RunStateRoundTrip),
    ("SteamGameState.SameAs ignores Name only", SameAsFields),
    ("AppSettings JSON property names are unchanged", SettingsPropertyNames),
    ("AppSettings tolerates nulls and parses DailyTime", SettingsNullsAndDailyTime),
    ("StartWithWindows: missing key stays unset; explicit true/false round-trip", StartWithWindowsLoad),
    ("StartWithWindows defaults on only for a genuine first install", AutoStartPolicy),
    ("Legacy reset pass: displayed completed counts restart", CompletedCountsForDisplay),
    ("GameLog tolerates nulls and is case-insensitive", GameLogLoads),
    ("VDF parser reads appmanifest and libraryfolders", VdfParses),
    ("Fmt.Bytes", FmtBytes),
    ("Missing ExcludedGames is an empty list", ExcludedGamesMissingIsEmpty),
    ("Exclusion prune keeps Steam keys when Steam or the library is unavailable", ExclusionPruneIsConservative),
    ("Exclusion list flags: check is Pending only; uncheck clears Pending and Complete", GameListFlagsCheckUncheck),
    ("Skip list PathIsUnderRoot matches a game folder and not a sibling", SkipListPathIsUnderRoot),
    ("Full scan due: 7+ days since LastFullScanDate (Chicago dates), seed 2026-11-28 -> 2026-12-05", FullScanDueLogic),
    ("America/Chicago date for the full-scan day", ChicagoDate),
    ("Migration: LastFullScanDate seeding and bad values", MigrateFullScanDate),
    ("Total is the sum of per-game figures; negatives ignored", TotalIsSum),
    ("Per-file counted savings: LZX only, real allocation", CountedSavingsRules),
    ("Baseline migration resets old counters/flags, keeps checked set and preferences, asks for a full scan, once", BaselineMigration),
    ("Load with pre-checked items: Pending (red), FIFO at the front, preempts; Complete stays green", PreCheckedAtLoad),
    ("Pre-checked item from a .07-era state.json (no Pending/Complete fields) becomes Pending", LegacyCheckedBecomesPending),
    ("Unchecking clears flags and queues normal compression: persisted, FIFO, no duplicates, not a decompress", UncheckQueuesCompress),
    ("Exclusion list rows: unchecked default, checked Pending red, Complete green", RowKinds),
    ("Exclusion list: only a click on the checkbox toggles, not the rest of the row", CheckboxHitTest),
    ("WOF backing parse: LZX vs other algorithm/provider (bytes captured from Windows)", WofBackingParse),
    ("Saved bytes come from real allocation before/after, never phantom", WofSavedBytes),
    ("Update handoff order: window closed -> pause -> current file done -> verify -> save -> launch", HandoffOrder),
    ("Update handoff: installer is not launched until the current file is finished (no timeout)", HandoffWaitsForCurrentFile),
    ("Update handoff: --update skips the window wait but still pauses first", HandoffUpdateFlagSkipsWindowWait),
    ("Update handoff: reopening the window while paused does not abort it", HandoffWindowReopenedKeepsGoing),
    ("Update handoff: re-verification failure resumes work, no launch", HandoffVerifyFailureResumes),
    ("Update handoff: installer fails to start, ends early, or has nothing to install -> work resumes (nothing-to-install reported separately)", HandoffLaunchFailureResumes),
    ("Update handoff: auto-install turned off while the window is open -> abandoned, never paused", HandoffAbandonedWhenAutoOff),
    ("Update handoff: app exit while waiting for the file cancels without resuming", HandoffCancelledOnExit),
    ("Update handoff: a higher version replaces the pending one until the launch is committed", HandoffReplaceKeepsHigher),
    ("Live Steam-update watcher: queue a changed fully-installed game even during a pass; skip unchanged, updating, excluded, or already queued", SteamUpdateQueueRules),
    ("Fully installed is the bit, not the value 4: 68 is ready, update-running states are not", FullyInstalledBit),
    ("Shared install: one walk, every app id marked, and every status total counts the folder once", SharedInstallCountsOnce),
    ("Soundtrack, workshop and sourcemods are discovered; download, temp and shader cache are not", InstalledContentRoots),
    ("Exclusion list: one shared folder ticks and unticks together", SharedExclusionToggle),
    ("Exclusion list: pending decompress completing notifies the UI and the shared folder reports Complete", PendingDecompressCompleteNotifies),
    ("Mid-pass: flags 68 is queued and a running update is not", MidPassNewInstallAndWorkshop),
    ("Baseline 2 catch-up queues only missing units, marks shared apps done, and leaves the schedule alone", BaselineCatchUp),
    ("ACF cache: startup and watcher queuing leave last-known state unchanged; it updates only after the game is processed", SteamAcfCacheOnlyAfterProcessing),
    ("Manual launch policy: newer stages, same shows, older never goes backwards (pending counts)", LaunchPolicyRules),
    ("Manual launch policy: same or higher version of the other flavor may switch; never downgrade", LaunchPolicyFlavorSwitch),
    ("Release assets: SHA256SUMS lookup by flavor filename; local sums always name SteamLZXTray.exe; installer is not a flavor asset", ReleaseAssetSums),
    ("Release assets: withframework/noframework names and aliases; installer is never chosen as a flavor update; stamps alias", ReleaseAssetNameFallbackAndFlavorAlias),
    ("Release crawl: newest flavor asset, then installer fallback; never downgrade", ReleaseCrawlRules),
    ("Asset names and the nothing-to-install exit code are shared with the native installer", SharedAssetNamesAndInstallerFallback),
    ("Release crawl: a broken newest release falls back to an older still-newer one, then to the installer; never below the running copy", ReleaseCandidatesFallBack),
    ("Update skip list: broken assets (by upload id) and installers with nothing to install are skipped until a re-upload or a newer release", UpdateSkipListRules),
    ("Release list JSON: asset ids are read, so a re-uploaded asset is a new candidate", ReleaseAssetIdsParsed),
    ("Update path brute force: random feeds with broken assets always end at the newest usable build, never loop, never relaunch an installer that had nothing", UpdatePathBruteForce),
    ("Downloads resume after a dropped connection (Range) and have no total time limit, only a limit on silence", ResumableDownloadRules),
    ("Instance link protocol: HELLO/SHOW/STAGED requests and replies", InstanceLinkProtocol),
    ("Instance link over a real named pipe: version exchange and staged offer", InstanceLinkPipe),
    ("Instance link: no running copy (or a pre-link build) -> null, so the launched copy falls back", InstanceLinkAbsent),
    ("Data guard: unstamped or older data is writable and gets stamped; never lowered", DataGuardOlderData),
    ("Data guard: data from a newer version is never written, reported once", DataGuardNewerData),
    ("Data guard: update handoff (old exits, new stamps) never trips the old or the new copy", DataGuardHandoffNoFalseTrip),
    ("Cleanup after an update: old/current update folders, installer leftovers and old extraction folders go; newer staged, data and current stay", LeftoverCleanupRules),
    ("Cleanup keeps the running build's extraction folder: bundle ID read from the exe, else loaded folder, else newest", ExtractFolderToKeep),
    ("Cleanup of a framework-dependent build: no newest-folder fallback, leftover unpack folders are removed", ExtractFolderFrameworkDependent),
    ("Flavor switch: noframework removes all unpack folders and known leftover runtime files in the install dir; self-contained keeps only its unpack folder; user data is never touched", FlavorSwitchRuntimeCleanup),
    ("Drive idle: WOF/System leftover is ignored, other-app I/O is detected, including during compact and right after a file; same for every published name", OtherIoDetectionIgnoresOwnAndSeesOtherApps),
    ("Status page: drive total and other-apps use the same EMA window, so other never reads higher than total", StatusPageDriveRatesStayConsistent),
    ("Sparse files: one full allocated range is cleared and compressed; a 4 KiB hole or a failed query is skipped and not cleared; undo restores the flag", SparseAllocatedRanges),
    ("Stale StagingSize, TargetBuildID and Bytes* stay installed; StateFlags 1042 is counted and a triggered walk waits", StaleManifestCountsAndLiveUpdateWaits),
    ("Flags 6 with bytes still to download is pending, still counted, and does not queue", QueuedUpdateFlags6DoesNotQueue),
    ("Flags 1030 is a pending update", InProgressFlags1030IsPending),
    ("Flags 4 with stale StagingSize, TargetBuildID and Bytes* is ready and not pending", StaleIdleFlags4IsReady),
    ("Flags 4 to 6 does not queue; 6 to 4 queues only for a new buildid", UpdateRequiredTransitionQueuesOnlyNewBuild),
    ("Scheduled pass skips a game at flags 6", ScheduledPassSkipsQueuedUpdate),
    ("A unit that flips to flags 6 before its walk is skipped and requeued", FlipToQueuedBeforeWalkIsRequeued),
    ("A pending state is never recorded into last-known Steam state", PendingStateIsNotLastKnown),
    ("Upgrade: pending trigger keys wait, then one walk when the buildid changes", UpgradePendingTriggersWaitForNewBuild),
    ("Queued Steam updates stay counted until the key completes, is dropped, or is excluded", QueuedCountStaysUntilSettled),
    ("A workshop startup resave that only changes timestamps queues nothing", WorkshopStartupResaveQueuesNothing),
    ("A changed workshop manifest queues that item and not the game", WorkshopManifestChangeQueuesOnlyTheItem),
    ("A workshop change never queues the game", WorkshopChangeDoesNotQueueTheGame),
    ("Workshop compression off does no workshop walks", WorkshopCompressionOffSkipsWalks),
    ("NeedsUpdate=1 defers the workshop item", WorkshopNeedsUpdateDefersTheItem),
    ("Upgrade seeds the workshop manifest baseline and queues nothing", WorkshopUpgradeSeedQueuesNothing),
};

int failed = 0;
foreach (var (name, body) in tests)
{
    try { body(); Console.WriteLine($"PASS  {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {name}: {ex.Message}"); }
}
Console.WriteLine(failed == 0 ? $"All {tests.Length} tests passed." : $"{failed} of {tests.Length} tests failed.");
return failed;

// ---------------------------------------------------------------------- helpers

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static string TempFile(string contents)
{
    string path = Path.Combine(Path.GetTempPath(), "lzxtest-" + Guid.NewGuid().ToString("N") + ".json");
    File.WriteAllText(path, contents);
    return path;
}

static T LoadJson<T>(string json, Func<T> fallback) where T : class
{
    string path = TempFile(json);
    try { return AtomicJson.Load(path, fallback); }
    finally { File.Delete(path); }
}

static HashSet<string> PropertyNames<T>(T value)
{
    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value, AtomicJson.Options));
    return doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
}

static void SameSet(HashSet<string> actual, string[] expected, string what)
{
    var missing = expected.Except(actual).ToList();
    var extra = actual.Except(expected).ToList();
    Check(missing.Count == 0 && extra.Count == 0,
        $"{what}: missing [{string.Join(", ", missing)}], unexpected [{string.Join(", ", extra)}]");
}

// ---------------------------------------------------------------------- tests

static void RunStatePropertyNames()
{
    SameSet(PropertyNames(new RunState()), new[]
    {
        "ActiveRun", "RunStartedUtc", "CurrentUnitKey", "LastCompletedRelPath", "CurrentUnitIncomplete",
        "TriggeredUnitKeys", "PendingTriggerKeys", "LastScheduledRunUtc", "LastRunCompletedUtc",
        "GameSavings", "LastFullScanDate", "FullScanActive", "DataBaseline", "RunFullScanNow", "RunBytesSaved", "RunFilesProcessed", "RunFilesCompressed",
        "HasPassStartSnapshot", "IgnoreGameLogForPass", "PassStartSnapshot", "HasLastKnownSteamState", "LastKnownSteamState",
        "HasWorkshopBaseline", "WorkshopBaseline", "PendingWorkshopKeys",
        "PendingGameListActions", "CompletedDecompressKeys", "DecompressStuck",
    }, "state.json");
    SameSet(PropertyNames(new SteamGameState()), new[] { "Name", "BuildId", "LastUpdated", "SizeOnDisk", "StateFlags" }, "snapshot entry");
}

static void LegacyStateLoads()
{
    // Shape written by builds before v2026.11.28.01 (no snapshot or last-known fields).
    var s = RunState.Normalize(LoadJson("""
        {
          "ActiveRun": "Scheduled",
          "CurrentUnitKey": "D:\\SteamLibrary|570",
          "LastCompletedRelPath": "game\\bin\\a.dll",
          "TriggeredUnitKeys": [],
          "PendingTriggerKeys": ["D:\\SteamLibrary|730"],
          "TotalBytesSaved": 123456789,
          "TotalFilesCompressed": 42,
          "RunFilesProcessed": 7
        }
        """, () => new RunState()));
    Check(s.ActiveRun == RunKind.Scheduled, "ActiveRun");
    Check(!s.HasPassStartSnapshot, "legacy pass must have no snapshot (triggers the one-time reset)");
    Check(!s.IgnoreGameLogForPass, "IgnoreGameLogForPass defaults to false");
    Check(!s.HasLastKnownSteamState && s.LastKnownSteamState.Count == 0, "no last-known baseline");
    Check(s.GameSavings.Count == 0 && s.TotalSavings() == (0, 0), "legacy lifetime totals are dropped (Total starts from per-game measurements)");
    Check(s.LastFullScanDate == "2026-11-28", "LastFullScanDate seeded on upgrade");
    Check(s.DataBaseline == 0, "legacy file is below the data baseline");
    Check(s.PendingTriggerKeys.Count == 1, "pending keys kept");
}

static void CurrentStateLoads()
{
    var s = RunState.Normalize(LoadJson("""
        {
          "ActiveRun": "Triggered",
          "TriggeredUnitKeys": ["D:\\SteamLibrary|570"],
          "PendingTriggerKeys": [],
          "HasPassStartSnapshot": true,
          "IgnoreGameLogForPass": true,
          "PassStartSnapshot": { "D:\\SteamLibrary|570": { "Name": "Dota 2", "BuildId": "1", "LastUpdated": "100", "SizeOnDisk": "5", "StateFlags": 4 } },
          "HasLastKnownSteamState": true,
          "LastKnownSteamState": { "D:\\SteamLibrary|570": { "Name": "Dota 2", "BuildId": "1", "LastUpdated": "100", "SizeOnDisk": "5", "StateFlags": 4 } }
        }
        """, () => new RunState()));
    Check(s.HasPassStartSnapshot && s.IgnoreGameLogForPass && s.HasLastKnownSteamState, "flags");
    Check(s.PassStartSnapshot.ContainsKey(@"d:\steamlibrary|570"), "snapshot keys are case-insensitive after load");
    Check(s.LastKnownSteamState[@"D:\STEAMLIBRARY|570"].StateFlags == SteamGameState.FullyInstalled, "last-known entry");
}

static void RunStateNulls()
{
    var s = RunState.Normalize(LoadJson("""
        { "PassStartSnapshot": null, "LastKnownSteamState": null, "PendingTriggerKeys": null, "TriggeredUnitKeys": null, "PendingGameListActions": null, "CompletedDecompressKeys": null, "WorkshopBaseline": null, "PendingWorkshopKeys": null }
        """, () => new RunState()));
    Check(s.PassStartSnapshot != null && s.LastKnownSteamState != null, "dictionaries");
    Check(s.PendingTriggerKeys != null && s.TriggeredUnitKeys != null, "lists");
    Check(s.PendingGameListActions != null && s.PendingGameListActions.Count == 0, "PendingGameListActions empty");
    Check(s.CompletedDecompressKeys != null && s.CompletedDecompressKeys.Count == 0, "CompletedDecompressKeys empty");
    Check(s.WorkshopBaseline != null && s.PendingWorkshopKeys != null && s.PendingWorkshopKeys.Count == 0, "workshop baseline and queue");
    Check(!s.DecompressStuck, "DecompressStuck defaults false");
}

static void RunStateRoundTrip()
{
    string path = Path.Combine(Path.GetTempPath(), "lzxtest-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var s = new RunState { ActiveRun = RunKind.Manual, HasPassStartSnapshot = true, RunBytesSaved = 9 };
        s.GameSavings["L|1"] = new GameSavings { Files = 3, SavedBytes = 77 };
        s.LastFullScanDate = "2026-12-05";
        s.PassStartSnapshot["L|1"] = new SteamGameState { Name = "A", BuildId = "2", StateFlags = 4 };
        AtomicJson.Save(path, s);
        AtomicJson.Save(path, s); // second save exercises the replace-with-backup path
        Check(File.Exists(path + ".bak"), "backup written");
        var back = RunState.Normalize(AtomicJson.Load(path, () => new RunState()));
        Check(back.ActiveRun == RunKind.Manual && back.HasPassStartSnapshot && back.RunBytesSaved == 9, "scalars");
        Check(back.GameSavings["l|1"].SavedBytes == 77 && back.TotalSavings() == (3, 77), "per-game savings persist (case-insensitive key)");
        Check(back.LastFullScanDate == "2026-12-05", "LastFullScanDate persists");
        Check(back.PassStartSnapshot["l|1"].BuildId == "2", "snapshot entry");
        Check(File.ReadAllText(path).Contains("\"Manual\""), "enums stored as strings");
    }
    finally
    {
        foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) File.Delete(f);
    }
}

static void SameAsFields()
{
    var a = new SteamGameState { Name = "X", BuildId = "1", LastUpdated = "2", SizeOnDisk = "3", StateFlags = 4 };
    SteamGameState With(Action<SteamGameState> change)
    {
        var c = new SteamGameState { Name = a.Name, BuildId = a.BuildId, LastUpdated = a.LastUpdated, SizeOnDisk = a.SizeOnDisk, StateFlags = a.StateFlags };
        change(c);
        return c;
    }
    Check(a.SameAs(With(c => c.Name = "Renamed")), "name is not part of the fingerprint");
    Check(!a.SameAs(With(c => c.BuildId = "9")), "buildid");
    Check(!a.SameAs(With(c => c.LastUpdated = "9")), "LastUpdated");
    Check(!a.SameAs(With(c => c.SizeOnDisk = "9")), "SizeOnDisk");
    Check(!a.SameAs(With(c => c.StateFlags = 1026)), "StateFlags");
}

static void SettingsPropertyNames()
{
    SameSet(PropertyNames(new AppSettings()), new[]
    {
        "CpuThresholdPercent", "DriveThresholdMBps", "ScheduleMode", "DailyTime", "IntervalHours", "WatchSteamUpdates", "CompressWorkshop",
        "MinFileSizeKB", "TreatFullscreenAsGame", "AutoInstallUpdates", "StartMenuShortcut", "CustomFolders", "ExcludedDrives",
        "ExcludedGames",
    }, "settings.json");
}

static void SettingsNullsAndDailyTime()
{
    var s = LoadJson("""{ "DailyTime": "22:15", "CustomFolders": null, "ExcludedDrives": ["e:\\"], "ScheduleMode": "Interval" }""",
        () => new AppSettings());
    Check(s.DailyTimeOfDay() == new TimeSpan(22, 15, 0), "DailyTime parsed");
    Check(s.ScheduleMode == ScheduleMode.Interval, "enum by name");
    Check(s.IsExcluded(@"E:\Games") && !s.IsExcluded(@"D:\Games"), "IsExcluded");
    Check(new AppSettings { DailyTime = "garbage" }.DailyTimeOfDay() == TimeSpan.FromHours(3), "bad DailyTime falls back to 03:00");
    Check(s.WatchSteamUpdates && s.AutoInstallUpdates && !s.CompressWorkshop, "missing properties keep defaults; workshop compression is off");
    Check(AppSettings.NormalizeKeys(s.ExcludedGames).Count == 0, "missing ExcludedGames is empty");
}

static void StartWithWindowsLoad()
{
    var missing = LoadJson("""{ "CpuThresholdPercent": 50, "StartMenuShortcut": true }""", () => new AppSettings());
    Check(missing.StartWithWindows == null, "older settings.json has no key, must not default to true");

    var off = LoadJson("""{ "StartWithWindows": false }""", () => new AppSettings());
    Check(off.StartWithWindows == false, "explicit false");

    var on = LoadJson("""{ "StartWithWindows": true }""", () => new AppSettings());
    Check(on.StartWithWindows == true, "explicit true");

    // Saving a settings object that never had the key must not invent it (upgrade must not rewrite the file to true).
    string path = TempFile("""{ "CpuThresholdPercent": 40 }""");
    try
    {
        var s = AtomicJson.Load(path, () => new AppSettings());
        Check(s.StartWithWindows == null, "load");
        s.CpuThresholdPercent = 41;
        AtomicJson.Save(path, s);
        string text = File.ReadAllText(path);
        Check(!text.Contains("StartWithWindows"), "null is omitted on save:\n" + text);
        Check(text.Contains("41"), "other fields still saved");
    }
    finally
    {
        foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) File.Delete(f);
    }
}

static void AutoStartPolicy()
{
    Check(AppSettings.DecideAutoStart(freshInstall: true, saved: null) == AppSettings.AutoStartAction.Enable, "fresh, no key");
    Check(AppSettings.DecideAutoStart(freshInstall: true, saved: false) == AppSettings.AutoStartAction.Enable, "fresh wins over a leftover value");
    Check(AppSettings.DecideAutoStart(freshInstall: false, saved: true) == AppSettings.AutoStartAction.Enable, "explicit true");
    Check(AppSettings.DecideAutoStart(freshInstall: false, saved: false) == AppSettings.AutoStartAction.Disable, "explicit false");
    Check(AppSettings.DecideAutoStart(freshInstall: false, saved: null) == AppSettings.AutoStartAction.RepairPathOnly, "upgrade, no key: do not add or remove");

    string dir = Path.Combine(Path.GetTempPath(), "lzxtest-fresh-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string settings = Path.Combine(dir, "settings.json");
        string state = Path.Combine(dir, "state.json");
        Check(AppSettings.IsFreshInstall(settings, state), "empty folder is a first install");
        File.WriteAllText(settings, "{}");
        Check(!AppSettings.IsFreshInstall(settings, state), "settings.json present");
        File.Delete(settings);
        File.WriteAllText(settings + ".bak", "{}");
        Check(!AppSettings.IsFreshInstall(settings, state), "settings.json.bak present");
        File.Delete(settings + ".bak");
        File.WriteAllText(state, "{}");
        Check(!AppSettings.IsFreshInstall(settings, state), "state.json present");
        File.Delete(state);
        File.WriteAllText(state + ".bak", "{}");
        Check(!AppSettings.IsFreshInstall(settings, state), "state.json.bak present");
    }
    finally { Directory.Delete(dir, true); }
}

static void CompletedCountsForDisplay()
{
    var started = new DateTime(2026, 11, 28, 22, 33, 41, DateTimeKind.Utc);
    var before = started.AddHours(-6);
    var after = started.AddMinutes(5);
    Check(RunState.CountsForDisplay(false, started, before), "normal pass still shows older log entries");
    Check(!RunState.CountsForDisplay(true, started, before), "reset pass hides completions from before the reset");
    Check(RunState.CountsForDisplay(true, started, after), "reset pass shows completions after the reset");
    Check(!RunState.CountsForDisplay(true, null, after), "reset pass with no start time shows none");
    Check(!RunState.CountsForDisplay(true, started, started), "completion exactly at reset time does not count");
}

static void GameLogLoads()
{
    var g = LoadJson("""{ "Steam": { "D:\\Lib|570": { "BuildId": "7" } }, "Folders": null }""", () => new GameLog());
    // Same normalization GameLog.Load applies.
    g.Steam = new Dictionary<string, GameLogEntry>(g.Steam ?? new(), StringComparer.OrdinalIgnoreCase);
    g.Folders = new Dictionary<string, FolderLogEntry>(g.Folders ?? new(), StringComparer.OrdinalIgnoreCase);
    Check(g.Steam[@"d:\lib|570"].BuildId == "7" && g.Folders.Count == 0, "entries");
}

static void VdfParses()
{
    string acfPath = TempFile("""
        "AppState"
        {
            "appid"        "570"
            "name"         "Dota 2"
            "StateFlags"   "4"
            "installdir"   "dota 2 beta"
            "LastUpdated"  "1700000000"
            "SizeOnDisk"   "123"
            "buildid"      "999"
            // comment
            "UserConfig" { "language" "english" }
        }
        """);
    try
    {
        var acf = AcfInfo.Read(acfPath);
        Check(acf != null, "parsed");
        Check(acf!.AppId == "570" && acf.Name == "Dota 2" && acf.InstallDir == "dota 2 beta", "strings");
        Check(acf.BuildId == "999" && acf.LastUpdated == "1700000000" && acf.SizeOnDisk == "123" && acf.StateFlags == 4, "fingerprint fields");
        var snap = SteamGameState.FromAcf(acf);
        Check(snap.Name == "Dota 2" && snap.BuildId == "999" && snap.StateFlags == 4, "FromAcf");
    }
    finally { File.Delete(acfPath); }

    var lf = VdfNode.Parse("""
        "libraryfolders"
        {
            "0" { "path" "C:\\Program Files (x86)\\Steam" }
            "1" { "path" "D:\\SteamLibrary" }
        }
        """).Node("libraryfolders")!;
    Check(lf.Ordered.Count == 2 && lf.Node("1")!.Str("path") == @"D:\SteamLibrary", "libraryfolders with escaped backslashes");
    Check(AcfInfo.Read("/nonexistent/appmanifest_1.acf") == null, "missing file -> null");
}

static void FmtBytes()
{
    Check(Fmt.Bytes(0) == "0 B", Fmt.Bytes(0));
    Check(Fmt.Bytes(1536) == $"{1.5:0.##} KB", Fmt.Bytes(1536));
    Check(Fmt.Bytes(5L * 1024 * 1024 * 1024) == "5 GB", Fmt.Bytes(5L * 1024 * 1024 * 1024));
}

static void ExcludedGamesMissingIsEmpty()
{
    var missing = LoadJson("""{ "CpuThresholdPercent": 50 }""", () => new AppSettings());
    Check(AppSettings.NormalizeKeys(missing.ExcludedGames).Count == 0, "missing key");
    var nul = LoadJson("""{ "ExcludedGames": null }""", () => new AppSettings());
    Check(AppSettings.NormalizeKeys(nul.ExcludedGames).Count == 0, "explicit null");
    var empty = LoadJson("""{ "ExcludedGames": [] }""", () => new AppSettings());
    Check(AppSettings.NormalizeKeys(empty.ExcludedGames).Count == 0, "empty array");
    var kept = AppSettings.NormalizeKeys(new List<string> { @"D:\Steam|220", @" D:\STEAM|220 ", "", "  " });
    Check(kept.Count == 1 && kept[0] == @"D:\Steam|220", "duplicates and blanks dropped, first casing kept");
}

static void ExclusionPruneIsConservative()
{
    var steamKey = @"D:\Library|730";
    var customGone = @"E:\OldFolder";
    var customKept = @"F:\Games";
    var saved = new[] { steamKey, customGone, customKept };
    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { customKept };
    var catalogued = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\Library" };

    var pruned = AppSettings.KeysToPrune(saved, keep, catalogued, steamFound: false);
    Check(pruned.SequenceEqual(new[] { customGone }), "Steam key kept when Steam was not found; missing custom folder pruned");

    keep.Clear();
    keep.Add(customKept);
    pruned = AppSettings.KeysToPrune(saved, keep, cataloguedSteamLibraries: new HashSet<string>(StringComparer.OrdinalIgnoreCase), steamFound: true);
    Check(pruned.SequenceEqual(new[] { customGone }), "Steam key kept when its library was not catalogued");

    pruned = AppSettings.KeysToPrune(saved, keep, catalogued, steamFound: true);
    Check(pruned.Count == 2 && pruned.Contains(steamKey) && pruned.Contains(customGone), "uninstalled Steam game pruned when its library was catalogued");

    keep.Add(steamKey);
    pruned = AppSettings.KeysToPrune(saved, keep, catalogued, steamFound: true);
    Check(pruned.SequenceEqual(new[] { customGone }), "installed Steam game and existing custom folder kept");

    Check(AppSettings.IsSteamExclusionKey(steamKey), "steam key");
    Check(AppSettings.IsSteamExclusionKey(@"C:\a|12"), "numeric appid");
    Check(!AppSettings.IsSteamExclusionKey(customKept), "custom path is not a Steam key");
    Check(!AppSettings.IsSteamExclusionKey("no-pipe"), "no pipe");
}

static void GameListFlagsCheckUncheck()
{
    var s = new RunState();
    s.SetPendingDecompress("L|1");
    s.SetPendingDecompress("L|2");
    Check(s.IsDecompressPending("l|1") && s.IsDecompressPending("L|2"), "check adds Pending");
    Check(!s.IsDecompressComplete("L|1"), "check is not Complete");
    s.SetDecompressComplete("L|1");
    Check(!s.IsDecompressPending("L|1") && s.IsDecompressComplete("L|1"), "finish moves Pending to Complete");
    Check(s.IsDecompressPending("L|2"), "other game still Pending");
    s.ClearDecompressFlags("L|1");
    Check(!s.IsDecompressPending("L|1") && !s.IsDecompressComplete("L|1"), "uncheck clears Pending and Complete");
    Check(s.IsDecompressPending("L|2"), "other game unchanged");
    s.SetDecompressComplete("L|2");
    s.SetPendingDecompress("L|2");
    Check(s.IsDecompressPending("L|2") && !s.IsDecompressComplete("L|2"), "re-check replaces Complete with Pending");

    var loaded = RunState.Normalize(LoadJson("""
        { "PendingGameListActions": [
            { "Key": "A|1", "Action": "Decompress" },
            { "Key": "a|1", "Action": "Compress" },
            { "Key": "", "Action": "Decompress" },
            null
          ],
          "CompletedDecompressKeys": ["A|1", "B|2"] }
        """, () => new RunState()));
    // Legacy Compress is dropped; last Decompress for A|1 is Pending, so Complete for A|1 is removed.
    Check(loaded.PendingGameListActions.Count == 1, "normalize drops blanks and legacy Compress");
    Check(loaded.PendingGameListActions[0].Key == "A|1" && loaded.IsDecompressPending("A|1"), "pending decompress kept");
    Check(!loaded.IsDecompressComplete("A|1") && loaded.IsDecompressComplete("B|2"), "Pending wins over Complete; other Complete kept");

    string path = Path.Combine(Path.GetTempPath(), "lzxtest-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var save = new RunState();
        save.SetPendingDecompress(@"D:\Steam|220");
        save.SetDecompressComplete(@"D:\Steam|440");
        AtomicJson.Save(path, save);
        var back = RunState.Normalize(AtomicJson.Load(path, () => new RunState()));
        Check(back.IsDecompressPending(@"d:\steam|220"), "pending round trip");
        Check(back.IsDecompressComplete(@"d:\steam|440"), "complete round trip");
        Check(File.ReadAllText(path).Contains("\"Decompress\""), "action stored as string");
    }
    finally
    {
        foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) File.Delete(f);
    }
}

static void SkipListPathIsUnderRoot()
{
    string root = @"c:\program files (x86)\steam\steamapps\common\Nuclear Dawn";
    Check(SkipList.PathIsUnderRoot(root, root), "root itself");
    Check(SkipList.PathIsUnderRoot(root + @"\nucleardawn\pak01_004.vpk", root), "file under root");
    Check(SkipList.PathIsUnderRoot(root.ToUpperInvariant() + @"\BASE\a.vtf", root), "case-insensitive");
    Check(!SkipList.PathIsUnderRoot(root + " extras\\x", root), "suffix sibling not under root");
    Check(!SkipList.PathIsUnderRoot(@"c:\program files (x86)\steam\steamapps\common\Other Game\file", root), "other game");
    Check(!SkipList.PathIsUnderRoot("", root) && !SkipList.PathIsUnderRoot(root, ""), "empty");
}

static void WofBackingParse()
{
    // Exact 20-byte FSCTL_GET_EXTERNAL_BACKING output captured on Stone-Gamer for an LZX file:
    // wofVersion=1 provider=2 fpVersion=1 algorithm=1 flags=0
    var lzx = new byte[512];
    BitConverter.GetBytes(1u).CopyTo(lzx, 0); BitConverter.GetBytes(2u).CopyTo(lzx, 4);
    BitConverter.GetBytes(1u).CopyTo(lzx, 8); BitConverter.GetBytes(1u).CopyTo(lzx, 12);
    Check(WofInfo.ParseBacking(lzx, 20) == WofState.BackedLzx, "file provider + LZX");
    var x4k = (byte[])lzx.Clone(); BitConverter.GetBytes(0u).CopyTo(x4k, 12);
    Check(WofInfo.ParseBacking(x4k, 20) == WofState.BackedOther, "XPRESS4K is backed but not LZX");
    var wim = (byte[])lzx.Clone(); BitConverter.GetBytes(1u).CopyTo(wim, 4);
    Check(WofInfo.ParseBacking(wim, 20) == WofState.BackedOther, "WIM provider is backed but not LZX");
    Check(WofInfo.ParseBacking(lzx, 8) == WofState.BackedOther, "short output: still backed (call succeeded)");
    Check(WofInfo.ParseBacking(null, 0) == WofState.BackedOther, "null buffer");
    Check(WofInfo.IsBacked(WofState.BackedLzx) && WofInfo.IsBacked(WofState.BackedOther), "backed states");
    Check(!WofInfo.IsBacked(WofState.NotBacked) && !WofInfo.IsBacked(WofState.Unknown), "not-backed and unknown are not backed");
}

static void WofSavedBytes()
{
    // Captured: 43,762,540-byte file, plain allocation 43,762,540, after LZX 20,414,464.
    Check(WofInfo.SavedBytes(43762540, 20414464) == 23348076, "real saving");
    // Re-SET on an already compressed file: allocation before == after -> nothing saved (was counted as size - after).
    Check(WofInfo.SavedBytes(20414464, 20414464) == 0, "already compressed saves nothing");
    Check(WofInfo.SavedBytes(100, 200) == 0, "never negative");
    Check(WofInfo.SavedBytes(100, -1) == 0, "failed size query saves nothing");
}

static void FullScanDueLogic()
{
    var d = (int y, int m, int day) => new DateOnly(y, m, day);
    Check(!SavingsMath.FullScanDue("2026-11-28", d(2026, 11, 28)), "same day");
    Check(!SavingsMath.FullScanDue("2026-11-28", d(2026, 12, 4)), "6 days");
    Check(SavingsMath.FullScanDue("2026-11-28", d(2026, 12, 5)), "exactly 7 days is due");
    Check(SavingsMath.FullScanDue("2026-11-28", d(2026, 12, 20)), "long overdue");
    Check(!SavingsMath.FullScanDue("2026-12-28", d(2027, 1, 3)), "year boundary, 6 days");
    Check(SavingsMath.FullScanDue("2026-12-28", d(2027, 1, 4)), "year boundary, 7 days");
    Check(SavingsMath.FullScanDue(null, d(2026, 11, 28)), "missing date is due");
    Check(SavingsMath.FullScanDue("garbage", d(2026, 11, 28)), "unreadable date is due");
    Check(!SavingsMath.FullScanDue("2026-12-05", d(2026, 11, 28)), "a future date (clock moved back) is not due");
    Check(SavingsMath.NextFullScanDate("2026-11-28") == d(2026, 12, 5), "next due after the seed is 2026-12-05");
    Check(SavingsMath.FormatDate(d(2026, 12, 5)) == "2026-12-05", "date format");
}

static void ChicagoDate()
{
    // 05:30 UTC on Nov 29 is 23:30 CST on Nov 28 (UTC-6); 06:00 UTC is already Nov 29 in Chicago.
    Check(SavingsMath.ChicagoToday(new DateTime(2026, 11, 29, 5, 30, 0, DateTimeKind.Utc)) == new DateOnly(2026, 11, 28), "before Chicago midnight");
    Check(SavingsMath.ChicagoToday(new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc)) == new DateOnly(2026, 11, 29), "after Chicago midnight");
}

static void MigrateFullScanDate()
{
    Check(SavingsMath.MigrateLastFullScanDate(null) == "2026-11-28", "null seeds");
    Check(SavingsMath.MigrateLastFullScanDate("") == "2026-11-28", "empty seeds");
    Check(SavingsMath.MigrateLastFullScanDate("nope") == "2026-11-28", "bad value seeds");
    Check(SavingsMath.MigrateLastFullScanDate("2026-12-05") == "2026-12-05", "a valid date is kept");
    var s = RunState.Normalize(new RunState { LastFullScanDate = "2026-12-05" });
    Check(s.LastFullScanDate == "2026-12-05", "Normalize keeps a saved date");
    Check(RunState.Normalize(new RunState()).LastFullScanDate == "2026-11-28", "Normalize seeds a missing date");
}

static void TotalIsSum()
{
    var s = new RunState();
    s.GameSavings["a"] = new GameSavings { Files = 2, SavedBytes = 100 };
    s.GameSavings["B"] = new GameSavings { Files = 3, SavedBytes = 250 };
    Check(s.TotalSavings() == (5, 350), "sum of games");
    s.GameSavings.Remove("a");
    Check(s.TotalSavings() == (3, 250), "removing a game (uninstall / exclusion decompress) lowers Total, no drift");
    s.GameSavings["neg"] = new GameSavings { Files = -4, SavedBytes = -9 };
    var n = RunState.Normalize(s);
    Check(n.TotalSavings() == (3, 250), "negative figures are clamped to 0 on load");
    Check(SavingsMath.Total(null) == (0, 0), "null is empty");
}

static void CountedSavingsRules()
{
    Check(WofInfo.CountedSavings(43762540, 20414464, WofState.BackedLzx) == 23348076, "LZX file: logical minus allocation");
    Check(WofInfo.CountedSavings(1000, 1000, WofState.BackedLzx) == 0, "no smaller allocation");
    Check(WofInfo.CountedSavings(1000, 600, WofState.NotBacked) == 0, "NTFS-compressed or sparse file is not WOF");
    Check(WofInfo.CountedSavings(1000, 600, WofState.BackedOther) == 0, "other WOF algorithm is not counted as LZX");
    Check(WofInfo.CountedSavings(1000, 600, WofState.Unknown) == 0, "unknown is not counted");
    Check(WofInfo.CountedSavings(1000, -1, WofState.BackedLzx) == 0, "failed size query is not counted");
}

static void BaselineMigration()
{
    var s = new RunState
    {
        ActiveRun = RunKind.Scheduled, CurrentUnitKey = "L|1", LastCompletedRelPath = "a", HasPassStartSnapshot = true,
        IgnoreGameLogForPass = true, DecompressStuck = true, RunBytesSaved = 5, RunFilesProcessed = 9, RunFilesCompressed = 4,
        HasLastKnownSteamState = true, DataBaseline = 0,
    };
    s.PassStartSnapshot["L|1"] = new SteamGameState { Name = "A", BuildId = "1", StateFlags = 4 };
    s.LastKnownSteamState["L|2"] = new SteamGameState { Name = "B", BuildId = "7", StateFlags = 4 };
    s.PendingTriggerKeys.Add("L|3");
    s.GameSavings["L|1"] = new GameSavings { Files = 99, SavedBytes = 999 };
    s.SetDecompressComplete("L|1");              // old Complete
    s.SetGameListAction("gone|9", GameListAction.Decompress);
    s.SetDecompressComplete("C:\\Folder");
    var fx = StateMigrations.Apply(s, new[] { "L|1", "C:\\Folder", "l|1" });
    Check(fx.Applied && fx.ResetGameLog && fx.ResetSkipList && !fx.CatchUp, "applies on a pre-baseline file and asks for the game-log and skip-list resets (the full scan covers content; no separate catch-up)");
    Check(s.DataBaseline == StateMigrations.Current, "baseline stamped");
    Check(s.GameSavings.Count == 0 && s.TotalSavings() == (0, 0), "inflated saved/lifetime counters reset");
    Check(s.CompletedDecompressKeys.Count == 0, "Complete flags reset");
    Check(s.PendingGameListActions.Count == 2 && s.IsDecompressPending("L|1") && s.IsDecompressPending("C:\\Folder"),
        "every checked game is Pending again (deduplicated), nothing else is queued");
    Check(!s.DecompressStuck && !s.IgnoreGameLogForPass, "stuck warning and legacy reset flag cleared");
    Check(s.ActiveRun == RunKind.None && !s.HasPassStartSnapshot && s.PassStartSnapshot.Count == 0 && s.CurrentUnitKey == null
          && s.PendingTriggerKeys.Count == 0 && s.RunFilesProcessed == 0 && s.RunBytesSaved == 0, "old pass and triggers dropped");
    Check(s.RunFullScanNow && !s.FullScanActive, "an immediate full scan is requested");
    Check(s.HasLastKnownSteamState && s.LastKnownSteamState["L|2"].BuildId == "7", "last known Steam state is kept (no re-trigger storm)");
    // A file already at the current baseline is never touched, whatever it holds (no blanket wipe).
    var current = new RunState { DataBaseline = StateMigrations.Current, FullScanActive = true };
    current.GameSavings["K|1"] = new GameSavings { Files = 5, SavedBytes = 50 };
    current.SetDecompressComplete("K|1");
    var noFx = StateMigrations.Apply(current, new[] { "K|1", "Z|9" });
    Check(!noFx.Applied && !noFx.ResetGameLog && !noFx.ResetSkipList && !noFx.CatchUp && current.TotalSavings() == (5, 50)
          && current.IsDecompressComplete("K|1") && !current.IsDecompressPending("Z|9") && current.FullScanActive && !current.RunFullScanNow,
        "a current-baseline file is left exactly as it is");
    // Second start: nothing happens again.
    s.GameSavings["L|1"] = new GameSavings { Files = 1, SavedBytes = 2 };
    s.RunFullScanNow = false;
    Check(!StateMigrations.Apply(s, new[] { "X" }).Applied, "runs once");
    Check(s.TotalSavings() == (1, 2) && !s.RunFullScanNow && s.PendingGameListActions.Count == 2, "second start changes nothing");
}

static void PreCheckedAtLoad()
{
    string nd = "c:\\program files (x86)\\steam|17710", a = "d:\\steamlibrary|1", b = "C:\\Games\\Folder";
    var s = new RunState();
    s.SetPendingDecompress("already|1");              // queued earlier: stays first
    s.SetDecompressComplete(a);                        // verified earlier: stays Complete (green)
    var added = s.EnsurePendingForChecked(new[] { nd, a, b, "ALREADY|1", nd.ToUpperInvariant() });
    Check(added.Count == 2 && added[0] == nd && added[1] == b, "only the unchecked-flag games are added, in checked order, no duplicates");
    Check(s.IsDecompressPending(nd) && !s.IsDecompressComplete(nd), "pre-checked ND is Pending and not Complete (the row is red)");
    Check(s.IsDecompressComplete(a) && !s.IsDecompressPending(a), "a verified Complete game stays green and is not re-queued");
    var keys = s.GameListKeys(GameListAction.Decompress);
    Check(keys.Count == 3 && keys[0] == "already|1" && keys[1] == nd && keys[2] == b, "FIFO among pending: existing first, then checked order");
    Check(s.GameListKeys(GameListAction.Decompress).Count > 0, "a non-empty Pending queue is what preempts a running pass and wakes the worker");
    Check(s.EnsurePendingForChecked(new[] { nd, a, b }).Count == 0, "idempotent: a second load adds nothing and does not reorder");
    Check(s.GameListKeys(GameListAction.Decompress).SequenceEqual(keys), "order unchanged");
}

static void LegacyCheckedBecomesPending()
{
    // Shape from Stone-Gamer: .07 state.json, ND checked in settings.json, no Pending/Complete fields at all.
    var s = RunState.Normalize(LoadJson("""
        { "ActiveRun": "Scheduled", "CurrentUnitKey": "c:\\program files (x86)\\steam|205100", "HasPassStartSnapshot": true, "IgnoreGameLogForPass": true }
        """, () => new RunState()));
    Check(s.PendingGameListActions.Count == 0 && s.CompletedDecompressKeys.Count == 0, "legacy file has neither list");
    StateMigrations.Apply(s, new[] { "c:\\program files (x86)\\steam|17710" });
    Check(s.IsDecompressPending("c:\\program files (x86)\\steam|17710"), "baseline migration puts the checked ND on Pending");
    // A .09-style file whose ND carries a Complete flag from the false 'decompressed' result.
    var s9 = new RunState();
    s9.SetDecompressComplete("c:\\program files (x86)\\steam|17710");
    Check(StateMigrations.Apply(s9, new[] { "c:\\program files (x86)\\steam|17710" }).Applied, "pre-baseline file migrates");
    Check(s9.IsDecompressPending("c:\\program files (x86)\\steam|17710") && !s9.IsDecompressComplete("c:\\program files (x86)\\steam|17710"),
        "migration turns a false Complete back into Pending");
}

static void UncheckQueuesCompress()
{
    string nd = "c:\\program files (x86)\\steam|17710";
    var s = new RunState();
    s.PendingTriggerKeys.Add("L|7");                  // an earlier Steam-update trigger
    s.SetPendingDecompress(nd);
    s.SetDecompressComplete(nd);
    Check(s.UncheckAndQueueCompress(nd.ToUpperInvariant()), "uncheck adds the game to the compression queue");
    Check(!s.IsDecompressPending(nd) && !s.IsDecompressComplete(nd), "Pending and Complete cleared");
    Check(s.GameListKeys(GameListAction.Decompress).Count == 0, "no decompress work is left, so nothing is boosted or preempted");
    Check(s.PendingTriggerKeys.Count == 2 && s.PendingTriggerKeys[0] == "L|7" && s.PendingTriggerKeys[1].Equals(nd, StringComparison.OrdinalIgnoreCase),
        "FIFO: joins behind earlier queued games");
    Check(!s.UncheckAndQueueCompress(nd) && s.PendingTriggerKeys.Count == 2, "unchecking again does not queue it twice");

    // Persisted across restarts.
    string path = Path.Combine(Path.GetTempPath(), "lzxtest-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        AtomicJson.Save(path, s);
        var back = RunState.Normalize(AtomicJson.Load(path, () => new RunState()));
        Check(back.PendingTriggerKeys.Count == 2 && back.PendingTriggerKeys.Any(k => k.Equals(nd, StringComparison.OrdinalIgnoreCase)), "queue survives a restart");
        // A re-check afterwards decompresses again; the later uncheck re-queues.
        back.SetPendingDecompress(nd);
        Check(back.IsDecompressPending(nd), "re-check is Pending again");
    }
    finally { foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) File.Delete(f); }
}

static void RowKinds()
{
    Check(GameListRows.Classify(false, false, false) == GameRowKind.Default, "unchecked is the default look");
    Check(GameListRows.Classify(false, true, true) == GameRowKind.Default, "unchecked ignores stale flags");
    Check(GameListRows.Classify(true, true, false) == GameRowKind.Pending, "checked + Pending is red");
    Check(GameListRows.Classify(true, false, false) == GameRowKind.Pending, "checked and not yet Complete is red");
    Check(GameListRows.Classify(true, false, true) == GameRowKind.Complete, "checked + Complete is green");
    Check(GameListRows.Classify(true, true, true) == GameRowKind.Pending, "Pending wins over a stale Complete");
}

static void CheckboxHitTest()
{
    var row = new System.Drawing.Rectangle(0, 40, 300, 18);   // the 3rd row of a list
    var glyph = new System.Drawing.Size(13, 13);
    var box = GameListRows.CheckboxRect(row, glyph);
    Check(box.X == GameListRows.GlyphLeft && box.Y == 40 + (18 - 13) / 2 && box.Size == glyph, "glyph rectangle");
    var centre = new System.Drawing.Point(box.X + box.Width / 2, box.Y + box.Height / 2);
    Check(GameListRows.IsOnCheckbox(centre, row, glyph), "centre of the checkbox toggles");
    Check(GameListRows.IsOnCheckbox(new System.Drawing.Point(box.Left - 1, centre.Y), row, glyph), "a pixel of slop around the glyph still counts");
    Check(!GameListRows.IsOnCheckbox(new System.Drawing.Point(150, centre.Y), row, glyph), "the game name does not toggle");
    Check(!GameListRows.IsOnCheckbox(new System.Drawing.Point(290, centre.Y), row, glyph), "the right end of the row does not toggle");
    Check(!GameListRows.IsOnCheckbox(new System.Drawing.Point(centre.X, row.Y - 1), row, glyph), "a point above the row (previous row) does not toggle");
    Check(!GameListRows.IsOnCheckbox(new System.Drawing.Point(centre.X, row.Bottom), row, glyph), "a point below the row (next row) does not toggle");
}

// ---------------------------------------------------------------------- update handoff

static (UpdateHandoff Handoff, FakeUpdateHost Host, List<string> Events) NewHandoff(
    bool windowOpen = false, bool verifyOk = true, Func<Task<int>?>? launch = null)
{
    var events = new List<string>();
    var host = new FakeUpdateHost(events) { WindowOpen = windowOpen };
    var staged = new StagedUpdate("v2099.01.01.01", Path.GetTempPath());
    var handoff = new UpdateHandoff(staged, host,
        _ => { lock (events) events.Add("verify"); return verifyOk; },
        _ => { lock (events) events.Add("launch"); return launch != null ? launch() : new TaskCompletionSource<int>().Task; },
        _ => { }, TimeSpan.FromMilliseconds(10));
    return (handoff, host, events);
}

static void Eventually(Func<bool> condition, string message)
{
    var until = DateTime.UtcNow.AddSeconds(5);
    while (!condition()) { if (DateTime.UtcNow > until) throw new Exception(message); Thread.Sleep(5); }
}

static string Joined(List<string> events) { lock (events) return string.Join(",", events); }

static void HandoffOrder()
{
    var (h, host, ev) = NewHandoff(windowOpen: true);
    using var cts = new CancellationTokenSource();
    var run = h.RunAsync(cts.Token);
    Thread.Sleep(100);
    Check(Joined(ev) == "", "nothing may happen while the window is open: " + Joined(ev));
    host.WindowOpen = false;
    Eventually(() => Joined(ev) == "hold,wait-held", "after the window closes it pauses and waits: " + Joined(ev));
    host.Held.SetResult();
    Eventually(() => Joined(ev) == "hold,wait-held,verify,save,launch", "order: " + Joined(ev));
    Check(!run.IsCompleted, "a launched handoff waits for the installer to stop this instance");
    cts.Cancel();
}

static void HandoffWaitsForCurrentFile()
{
    var (h, host, ev) = NewHandoff();
    using var cts = new CancellationTokenSource();
    _ = h.RunAsync(cts.Token);
    Eventually(() => Joined(ev) == "hold,wait-held", "pause requested: " + Joined(ev));
    Thread.Sleep(300); // a long file: still compressing
    Check(Joined(ev) == "hold,wait-held", "installer must not start while the current file is running: " + Joined(ev));
    host.Held.SetResult();
    Eventually(() => Joined(ev).EndsWith("launch"), "launches once the file is done: " + Joined(ev));
    cts.Cancel();
}

static void HandoffUpdateFlagSkipsWindowWait()
{
    var (h, host, ev) = NewHandoff(windowOpen: true);
    h.SkipWindowWait();
    using var cts = new CancellationTokenSource();
    _ = h.RunAsync(cts.Token);
    Eventually(() => Joined(ev) == "hold,wait-held", "--update pauses with the window still open: " + Joined(ev));
    host.Held.SetResult();
    Eventually(() => Joined(ev).EndsWith("launch"), "then launches: " + Joined(ev));
    cts.Cancel();
}

static void HandoffWindowReopenedKeepsGoing()
{
    var (h, host, ev) = NewHandoff();
    using var cts = new CancellationTokenSource();
    var run = h.RunAsync(cts.Token);
    Eventually(() => Joined(ev) == "hold,wait-held", "paused: " + Joined(ev));
    host.WindowOpen = true; // reopened during the pause
    Thread.Sleep(50);
    host.Held.SetResult();
    Eventually(() => Joined(ev).EndsWith("launch"), "still launches with the window open: " + Joined(ev));
    Check(!Joined(ev).Contains("end-hold"), "the hold must not be released");
    cts.Cancel();
}

static void HandoffVerifyFailureResumes()
{
    var (h, host, ev) = NewHandoff(verifyOk: false);
    host.Held.SetResult();
    var outcome = h.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    Check(outcome == HandoffOutcome.VerifyFailed, "outcome " + outcome);
    Check(Joined(ev) == "hold,wait-held,verify,end-hold", "order: " + Joined(ev));
}

static void HandoffLaunchFailureResumes()
{
    var (h, host, ev) = NewHandoff(launch: () => null);
    host.Held.SetResult();
    var outcome = h.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    Check(outcome == HandoffOutcome.LaunchFailed, "could not start: outcome " + outcome);
    Check(Joined(ev) == "hold,wait-held,verify,save,launch,end-hold", "could not start: " + Joined(ev));

    var (h2, host2, ev2) = NewHandoff(launch: () => Task.FromResult(1)); // installer exited without stopping us
    host2.Held.SetResult();
    outcome = h2.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    Check(outcome == HandoffOutcome.LaunchFailed, "ended early: outcome " + outcome);
    Check(Joined(ev2).EndsWith("launch,end-hold"), "ended early: " + Joined(ev2));

    // The native installer found nothing for this copy: a distinct outcome, so the updater stops relaunching it.
    var (h3, host3, ev3) = NewHandoff(launch: () => Task.FromResult(UpdateHandoff.NothingToInstallExitCode));
    host3.Held.SetResult();
    outcome = h3.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    Check(outcome == HandoffOutcome.NothingToInstall, "nothing to install: outcome " + outcome);
    Check(Joined(ev3).EndsWith("launch,end-hold"), "nothing to install resumes work: " + Joined(ev3));
}

static void HandoffAbandonedWhenAutoOff()
{
    var (h, host, ev) = NewHandoff(windowOpen: true);
    host.AutoInstallAllowed = false;
    var outcome = h.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    Check(outcome == HandoffOutcome.Abandoned, "outcome " + outcome);
    Check(Joined(ev) == "", "never paused: " + Joined(ev));
}

static void HandoffCancelledOnExit()
{
    var (h, host, ev) = NewHandoff();
    using var cts = new CancellationTokenSource();
    var run = h.RunAsync(cts.Token);
    Eventually(() => Joined(ev) == "hold,wait-held", "paused: " + Joined(ev));
    cts.Cancel();
    try { run.GetAwaiter().GetResult(); throw new Exception("expected cancellation"); }
    catch (OperationCanceledException) { }
    Check(Joined(ev) == "hold,wait-held", "no launch and no resume on exit: " + Joined(ev));
}

static void HandoffReplaceKeepsHigher()
{
    var launched = new List<string>();
    var events = new List<string>();
    var host = new FakeUpdateHost(events);
    var lower = new StagedUpdate("v2099.01.01.01", Path.GetTempPath());
    var higher = new StagedUpdate("v2099.01.01.02", Path.GetTempPath());
    var h = new UpdateHandoff(lower, host, _ => true, u => { lock (launched) launched.Add(u.Tag); return new TaskCompletionSource<int>().Task; }, _ => { }, TimeSpan.FromMilliseconds(10));
    using var cts = new CancellationTokenSource();
    _ = h.RunAsync(cts.Token);
    Eventually(() => Joined(events) == "hold,wait-held", "paused: " + Joined(events));
    Check(h.TryReplace(higher, skipWindowWait: true), "replace while waiting for the current file");
    host.Held.SetResult();
    Eventually(() => { lock (launched) return launched.Count == 1; }, "launched");
    Check(launched[0] == "v2099.01.01.02", "the higher version is launched, got " + launched[0]);
    Check(h.Committed && !h.TryReplace(new StagedUpdate("v2099.01.01.03", Path.GetTempPath()), true), "no replace once committed");
    cts.Cancel();
}


static void SteamUpdateQueueRules()
{
    const int installed = SteamGameState.FullyInstalled; // 4
    const int updating = 1026;

    // The decision does not take "a pass is in progress": live watching stays on and queues during a pass too.
    Check(SteamUpdateQueue.ShouldQueue(installed, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "changed, fully installed, not excluded -> queue (including during a pass)");
    Check(!SteamUpdateQueue.ShouldQueue(installed, knownSame: true, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "same as last-known state -> not queued");
    Check(!SteamUpdateQueue.ShouldQueue(updating, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "update started without FullyInstalled -> wait for a later write");
    Check(SteamUpdateQueue.ShouldQueue(SteamGameState.FullyInstalled | SteamGameState.SharedOnly, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "FullyInstalled|SharedOnly (68) is ready and is queued");
    Check(!SteamUpdateQueue.ShouldQueue(installed, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: true, alreadyPending: false),
        "excluded -> not queued");
    Check(!SteamUpdateQueue.ShouldQueue(installed, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: true),
        "already on the pending-trigger queue -> not queued again");
    Check(!SteamUpdateQueue.ShouldQueue(installed, knownSame: false, hasLastKnownBaseline: false, gameLogBuildMatches: true, excluded: false, alreadyPending: false),
        "no last-known baseline, game-log buildid already matches -> not queued (legacy first-run behavior)");
    Check(SteamUpdateQueue.ShouldQueue(installed, knownSame: false, hasLastKnownBaseline: false, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "no last-known baseline and no matching game-log buildid -> queue");
}

static void SteamAcfCacheOnlyAfterProcessing()
{
    static SteamGameState Game(string name, string build, string updated = "100", string size = "5", int flags = SteamGameState.FullyInstalled) =>
        new() { Name = name, BuildId = build, LastUpdated = updated, SizeOnDisk = size, StateFlags = flags };

    const string dota = @"D:\SteamLibrary|570";
    const string cs2 = @"D:\SteamLibrary|730";
    const string tf2 = @"D:\SteamLibrary|440";

    var lastKnown = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [dota] = Game("Dota 2", "1"),
        [cs2] = Game("CS2", "10"),
    };
    var before = SteamUpdateQueue.CloneCache(lastKnown);
    var current = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [dota] = Game("Dota 2", "2", "200", "9"),
        [cs2] = Game("CS2", "10"),
        [tf2] = Game("TF2", "3"),
    };

    var found = SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>());
    Check(found.Count == 2
          && found.Exists(d => d.Key == dota && d.Why == "changed since last known state")
          && found.Exists(d => d.Key == tf2 && d.Why == "new"),
        "startup/scan detections are queued");
    Check(SteamUpdateQueue.SameCache(before, lastKnown), "startup/scan queuing leaves the cached ACF state unchanged");

    bool knownSame = lastKnown.TryGetValue(dota, out var prev) && prev.SameAs(current[dota]);
    Check(!knownSame && SteamUpdateQueue.ShouldQueue(SteamGameState.FullyInstalled, knownSame, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "watcher hit on a changed game is queued");
    Check(SteamUpdateQueue.SameCache(before, lastKnown), "watcher queuing leaves the cached ACF state unchanged");

    SteamUpdateQueue.RecordProcessed(lastKnown, dota, current[dota]);
    Check(lastKnown[dota].SameAs(current[dota]) && lastKnown[dota].BuildId == "2", "a queued game's cached ACF state updates only after processing");
    Check(lastKnown[cs2].BuildId == "10" && lastKnown[cs2].SameAs(before[cs2]), "other games in the cache are left alone");
    Check(!lastKnown.ContainsKey(tf2), "a queued but not-yet-processed game is not written into the cache");
    Check(!SteamUpdateQueue.SameCache(before, lastKnown), "the cache differs from the pre-process snapshot only after processing");

    var still = SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>());
    Check(still.TrueForAll(d => d.Key != dota) && still.Exists(d => d.Key == tf2),
        "after processing, that game is no longer seen as changed; the unprocessed new game still is");

    var snap = SteamUpdateQueue.CloneCache(before);
    var snapBefore = SteamUpdateQueue.CloneCache(snap);
    var lastKnownForMid = SteamUpdateQueue.CloneCache(before);
    var mid = SteamUpdateQueue.DetectChanges(current, snap, lastKnownForMid, _ => false, Array.Empty<string>());
    Check(mid.Exists(d => d.Key == dota && d.Why == "changed during the pass"), "pass-start compare still queues");
    Check(SteamUpdateQueue.SameCache(snapBefore, snap) && SteamUpdateQueue.SameCache(before, lastKnownForMid),
        "pass-start compare does not write the snapshot or last-known cache");
}

static void FullyInstalledBit()
{
    Check(SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled), "4");
    Check(SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.SharedOnly), "68 FullyInstalled|SharedOnly");
    Check(SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.AppRunning), "game running is still installed");
    Check(SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.UpdateRequired), "update available, files already there");
    Check(!SteamGameState.IsFullyInstalled(0), "invalid");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.Uninstalled), "uninstalled");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.FilesMissing), "files missing");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.UpdateRunning), "update running");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.UpdatePaused), "update paused");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.UpdateStarted), "update started");
    Check(!SteamGameState.IsFullyInstalled(SteamGameState.FullyInstalled | SteamGameState.Downloading), "downloading");
    Check(!SteamGameState.IsFullyInstalled(1026), "update started without the installed bit");
}

static AcfInfo Acf(string id, string name, string dir, int flags, string build = "1") => new()
{
    AppId = id, Name = name, InstallDir = dir, StateFlags = flags, BuildId = build, ManifestPath = "appmanifest_" + id + ".acf",
};

static void SharedInstallCountsOnce()
{
    string root = Path.Combine(Path.GetTempPath(), "lzxshare-" + Guid.NewGuid().ToString("N"));
    string apps = Path.Combine(root, "steamapps");
    try
    {
        Directory.CreateDirectory(Path.Combine(apps, "common", "Half-Life 2"));
        Directory.CreateDirectory(Path.Combine(apps, "common", "Portal"));
        var acfs = new[]
        {
            Acf("220", "Half-Life 2", "Half-Life 2", 4, "9"),
            Acf("340", "Half-Life 2: Lost Coast", "Half-Life 2", 68, "3"),
            Acf("380", "Half-Life 2: Episode One", "Half-Life 2", 68, "4"),
            Acf("420", "Half-Life 2: Episode Two", "Half-Life 2", 68, "5"),
            Acf("400", "Portal", "Portal", 4, "8"),
        };
        var walks = InstallLayout.Walks(InstallLayout.DiscoverApps(root, apps, acfs, Directory.Exists));
        Check(walks.Count == 2, "two folders, not five apps");
        var hl2 = walks.Single(w => w.AppKeys.Any(k => k.EndsWith("|220")));
        Check(hl2.Apps.Count == 4 && hl2.Roots.Count == 1 && hl2.AppKeys.Count == 4, "one walk, four app ids, one folder");
        Check(hl2.AppKeys.Select(k => k[(k.LastIndexOf('|') + 1)..]).OrderBy(s => s).SequenceEqual(new[] { "220", "340", "380", "420" }),
            "every app id is on the walk so each can be marked complete");

        var savings = new Dictionary<string, GameSavings>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in hl2.AppKeys)
            savings[k] = new GameSavings { Files = 12, SavedBytes = 5000 }; // the old triple-count
        InstallStats.StoreGroupSavings(savings, hl2.Key, hl2.AppKeys, new GameSavings { Files = 12, SavedBytes = 5000 });
        var portal = walks.Single(w => w.Key.EndsWith("|400"));
        InstallStats.StoreGroupSavings(savings, portal.Key, portal.AppKeys, new GameSavings { Files = 3, SavedBytes = 100 });
        long processed = 0, compressed = 0, bytes = 0;
        InstallStats.AddWalk(ref processed, ref compressed, ref bytes, 40, 12, 5000); // shared folder once
        InstallStats.AddWalk(ref processed, ref compressed, ref bytes, 8, 3, 100);
        var (files, saved) = SavingsMath.Total(savings.Values);
        var counts = InstallStats.Counts(walks.Select(_ => new InstallStats.UnitCount(false, true)));
        Check(savings.Count == 2 && files == 15 && saved == 5100, "GameSavings and the all-time total count each folder once");
        Check(processed == 48 && compressed == 15 && bytes == 5100, "this pass's checked, compressed and saved figures are one walk each");
        Check(counts.Done == 2 && counts.Total == 2 && counts.Excluded == 0, "games done/total is folders, not app ids");
        Check(EngineStatus.GamesLine(counts.Done, counts.Total) == "2 of 2 games/folders", "status games line");
        Check(EngineStatus.RunLine(processed, compressed, bytes) == "48 checked, 15 compressed, 4.98 KB saved", "status this-pass line");
        Check(EngineStatus.AllTimeLine(files, saved) == "15 files, 4.98 KB saved", "status all-time line");
        var excluded = InstallStats.Counts(new[] { new InstallStats.UnitCount(true, false), new InstallStats.UnitCount(false, true) });
        Check(excluded.Excluded == 1 && excluded.Total == 1 && excluded.Done == 1, "an excluded shared folder is one excluded game");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}

static void InstalledContentRoots()
{
    string root = Path.Combine(Path.GetTempPath(), "lzxroot-" + Guid.NewGuid().ToString("N"));
    string apps = Path.Combine(root, "steamapps");
    try
    {
        Directory.CreateDirectory(Path.Combine(apps, "common", "Game"));
        Directory.CreateDirectory(Path.Combine(apps, "music", "Game")); // common wins
        Directory.CreateDirectory(Path.Combine(apps, "music", "ASTRONEER Soundtrack"));
        Directory.CreateDirectory(Path.Combine(apps, "workshop", "content", "570"));
        Directory.CreateDirectory(Path.Combine(apps, "downloading", "1"));
        Directory.CreateDirectory(Path.Combine(apps, "temp"));
        Directory.CreateDirectory(Path.Combine(apps, "shadercache", "570"));
        Directory.CreateDirectory(Path.Combine(apps, "sourcemods", "mymod"));
        Check(InstallLayout.IsLeftAlone("downloading") && InstallLayout.IsLeftAlone("temp") && InstallLayout.IsLeftAlone("shadercache"), "transient and shader cache");
        Check(!InstallLayout.IsLeftAlone("common") && !InstallLayout.IsLeftAlone("music") && !InstallLayout.IsLeftAlone("workshop") && !InstallLayout.IsLeftAlone("sourcemods"), "installed content");
        var acfs = new[]
        {
            Acf("570", "Game", "Game", 4),
            Acf("571010", "ASTRONEER Soundtrack", "ASTRONEER Soundtrack", 4),
        };
        var found = InstallLayout.DiscoverApps(root, apps, acfs, Directory.Exists);
        var game = found.Single(a => a.Acf.AppId == "570");
        var ost = found.Single(a => a.Acf.AppId == "571010");
        Check(game.InstallRoot != null && game.InstallRoot.Contains("common") && game.WorkshopRoot != null && game.WorkshopRoot.Contains(Path.Combine("workshop", "content", "570")),
            "workshop belongs to the owning app, and common beats music");
        Check(ost.InstallRoot != null && ost.InstallRoot.Contains("music") && ost.WorkshopRoot == null, "music-only folder is a unit");
        Check(found.SelectMany(a => a.Roots).All(r => !r.Contains("downloading") && !r.Contains("shadercache") && !r.Contains("workshop") && !InstallLayout.IsLeftAlone(Path.GetFileName(r) ?? "")),
            "download, shader cache and workshop content are not part of the game walk");
        var gameWalk = InstallLayout.Walks(found).Single(w => w.AppKeys.Any(k => k.EndsWith("|570")));
        Check(gameWalk.Roots.All(r => !r.Contains("workshop")) && gameWalk.WorkshopRoots.Count == 1,
            "the workshop folder is known, and the game walk does not enter it");
        var mods = InstallLayout.SourceModFolders(apps);
        Check(mods.Count == 1 && mods[0].EndsWith("mymod"), "sourcemod is its own unit");

        var sharedDepot = new List<InstallLayout.AppInstall>
        {
            new() { Key = "L|1", Acf = Acf("1", "A", "A", 4), Roots = { @"C:\common\A", @"C:\depots\shared" }, InstallRoot = @"C:\common\A" },
            new() { Key = "L|2", Acf = Acf("2", "B", "B", 4), Roots = { @"C:\common\B", @"C:\depots\shared" }, InstallRoot = @"C:\common\B" },
            new() { Key = "L|3", Acf = Acf("3", "C", "C", 4), Roots = { @"C:\common\C" }, InstallRoot = @"C:\common\C" },
        };
        InstallLayout.LinkShared(sharedDepot);
        var depotWalks = InstallLayout.Walks(sharedDepot);
        Check(depotWalks.Count == 2 && depotWalks.Single(w => w.AppKeys.Count == 2).Roots.Count == 3, "a shared depot folder links those apps into one walk");
        Check(InstallLayout.CanonicalKey(sharedDepot, "L|2") == InstallLayout.CanonicalKey(sharedDepot, "L|1"), "one canonical key");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}

static void SharedExclusionToggle()
{
    var apps = new List<InstallLayout.AppInstall>
    {
        new() { Key = "L|220", Acf = Acf("220", "Half-Life 2", "Half-Life 2", 4), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|340", Acf = Acf("340", "Lost Coast", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|380", Acf = Acf("380", "Episode One", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|420", Acf = Acf("420", "Episode Two", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|400", Acf = Acf("400", "Portal", "Portal", 4), Roots = { @"C:\Portal" }, GroupKey = "L|400" },
    };
    var rows = apps.Select(a => new InstallLayout.ExclusionRow { Key = a.Key }).ToList();
    var touched = InstallLayout.ToggleExclusion(apps, rows, "L|380", true);
    Check(touched.Count == 4 && rows.Where(r => r.Key != "L|400").All(r => r.Excluded && r.Pending && !r.Complete), "ticking one excludes and pendings the whole folder");
    Check(rows.Single(r => r.Key == "L|400") is { Excluded: false, Pending: false }, "a different folder is left alone");
    Check(InstallLayout.CanonicalKey(apps, "L|420") == "L|220", "the folder is queued once, on the canonical app");
    InstallLayout.ToggleExclusion(apps, rows, "L|220", false);
    Check(rows.All(r => !r.Excluded && !r.Pending && !r.Complete), "unticking one restores every app that shares the folder");
}

static void PendingDecompressCompleteNotifies()
{
    // Half-Life 2, Lost Coast, Episode One and Episode Two share one folder. Ticking any of them
    // pends the whole folder. The open list has already previewed those rows red.
    var apps = new List<InstallLayout.AppInstall>
    {
        new() { Key = "L|220", Acf = Acf("220", "Half-Life 2", "Half-Life 2", 4), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|340", Acf = Acf("340", "Lost Coast", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|380", Acf = Acf("380", "Episode One", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|420", Acf = Acf("420", "Episode Two", "Half-Life 2", 68), Roots = { @"C:\Half-Life 2" }, GroupKey = "L|220" },
        new() { Key = "L|400", Acf = Acf("400", "Portal", "Portal", 4), Roots = { @"C:\Portal" }, GroupKey = "L|400" },
    };
    var rows = apps.Select(a => new InstallLayout.ExclusionRow { Key = a.Key }).ToList();
    InstallLayout.ToggleExclusion(apps, rows, "L|380", true);
    var group = InstallLayout.GroupKeys(apps, "L|380");
    Check(group.Select(k => k[(k.LastIndexOf('|') + 1)..]).OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(new[] { "220", "340", "380", "420" }),
        "the decompress job covers every app on the shared folder");

    var settings = new AppSettings();
    var state = new RunState();
    foreach (var row in rows)
    {
        if (!row.Excluded) continue;
        settings.ExcludedGames.Add(row.Key);
        state.SetPendingDecompress(row.Key);
    }
    const string other = "L|500";
    settings.ExcludedGames.Add(other);
    state.SetPendingDecompress(other);

    var items = new List<ExcludableItem>
    {
        new() { Key = "L|220", DisplayName = "Half-Life 2 (220)", Excluded = true, Pending = true },
        new() { Key = "L|340", DisplayName = "Half-Life 2: Lost Coast (340)", Excluded = true, Pending = true },
        new() { Key = "L|380", DisplayName = "Half-Life 2: Episode One (380)", Excluded = true, Pending = true },
        new() { Key = "L|420", DisplayName = "Half-Life 2: Episode Two (420)", Excluded = true, Pending = true },
        new() { Key = "L|400", DisplayName = "Portal (400)" },
        new() { Key = other, DisplayName = "Other (500)", Excluded = true, Pending = true },
    };

    int notifies = 0;
    string path = Path.Combine(Path.GetTempPath(), "lzxtest-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        ExclusionListSync.CompletePending(state, group, () => AtomicJson.Save(path, state), () =>
        {
            notifies++;
            var saved = RunState.Normalize(AtomicJson.Load(path, () => new RunState()));
            Check(group.All(saved.IsDecompressComplete) && group.All(k => !saved.IsDecompressPending(k)),
                "the save lands before the UI is told");
            Check(saved.IsDecompressPending(other) && !saved.IsDecompressComplete(other),
                "a different pending game is not completed");
            // What the open Exclusion list does on the notification: repaint from engine state.
            ExclusionListSync.ApplyFlags(items, settings, state);
        });
    }
    finally { foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) File.Delete(f); }

    Check(notifies == 1, "the open list is notified once when Pending becomes Complete");
    foreach (var key in group)
    {
        var item = items.Single(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        Check(item.Excluded && item.Complete && !item.Pending, key + " reports Complete");
        Check(GameListRows.Classify(item.Excluded, item.Pending, item.Complete) == GameRowKind.Complete, key + " paints green");
    }
    var portal = items.Single(i => i.Key == "L|400");
    Check(!portal.Excluded && !portal.Pending && !portal.Complete
        && GameListRows.Classify(portal.Excluded, portal.Pending, portal.Complete) == GameRowKind.Default,
        "an unticked game stays the default colour");
    var still = items.Single(i => i.Key == other);
    Check(still.Excluded && still.Pending && !still.Complete
        && GameListRows.Classify(still.Excluded, still.Pending, still.Complete) == GameRowKind.Pending,
        "another game that is still decompressing stays red");
}

static SteamGameState Snap(string name, string build, int flags = 4) =>
    new() { Name = name, BuildId = build, LastUpdated = "1", SizeOnDisk = "1", StateFlags = flags };

static void MidPassNewInstallAndWorkshop()
{
    const string old = "L|220";
    var snap = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase) { [old] = Snap("Half-Life 2", "9") };
    var current = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [old] = Snap("Half-Life 2", "9"),
        ["L|340"] = Snap("Lost Coast", "3", SteamGameState.FullyInstalled | SteamGameState.SharedOnly),
        ["L|9"] = Snap("Updating", "1", SteamGameState.FullyInstalled | SteamGameState.UpdateRunning),
    };
    var mid = SteamUpdateQueue.DetectChanges(current, snap, null, _ => false, Array.Empty<string>());
    Check(mid.Count == 1 && mid[0].Key == "L|340" && mid[0].Why == "installed during the pass", "flags 68 is queued mid-pass");
}

static void BaselineCatchUp()
{
    var scheduled = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    var finished = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    var state = new RunState
    {
        DataBaseline = 1,
        ActiveRun = RunKind.None,
        LastScheduledRunUtc = scheduled,
        LastRunCompletedUtc = finished,
        LastFullScanDate = "2026-12-01",
        FullScanActive = false,
        RunFullScanNow = false,
        HasPassStartSnapshot = false,
        RunStartedUtc = finished,
        HasLastKnownSteamState = true,
    };
    var fx = StateMigrations.Apply(state, Array.Empty<string>());
    Check(fx.Applied && fx.CatchUp && !fx.ResetGameLog && !fx.ResetSkipList, "baseline 1 raises the catch-up flag and resets nothing");
    Check(state.DataBaseline == StateMigrations.Current, "baseline stamped at 2");
    Check(state.LastScheduledRunUtc == scheduled && state.LastRunCompletedUtc == finished && state.ActiveRun == RunKind.None
          && state.LastFullScanDate == "2026-12-01" && !state.FullScanActive && !state.RunFullScanNow && !state.HasPassStartSnapshot
          && state.RunStartedUtc == finished && state.PendingTriggerKeys.Count == 0,
        "the schedule and the pass are unchanged by the flag");
    var again = StateMigrations.Apply(state, Array.Empty<string>());
    Check(!again.Applied && !again.CatchUp && state.LastScheduledRunUtc == scheduled && state.PendingTriggerKeys.Count == 0,
        "the same baseline does not fire again");

    var hl2 = new InstallLayout.Walk
    {
        Key = "L|220",
        AppKeys = { "L|220", "L|340", "L|380", "L|420" },
        Apps =
        {
            Acf("220", "Half-Life 2", "Half-Life 2", 4, "9"),
            Acf("340", "Lost Coast", "Half-Life 2", 68, "3"),
            Acf("380", "Episode One", "Half-Life 2", 68, "4"),
            Acf("420", "Episode Two", "Half-Life 2", 68, "5"),
        },
        Roots = { @"C:\Half-Life 2" },
    };
    var portal = new InstallLayout.Walk
    {
        Key = "L|400",
        AppKeys = { "L|400" },
        Apps = { Acf("400", "Portal", "Portal", 4, "8") },
        Roots = { @"C:\Portal" },
    };
    var ost = new InstallLayout.Walk
    {
        Key = "L|571010",
        AppKeys = { "L|571010" },
        Apps = { Acf("571010", "ASTRONEER Soundtrack", "ASTRONEER Soundtrack", 4, "2") },
        Roots = { @"C:\music\ASTRONEER Soundtrack" },
    };
    var withWorkshop = new InstallLayout.Walk
    {
        Key = "L|570",
        AppKeys = { "L|570" },
        Apps = { Acf("570", "Game", "Game", 4, "7") },
        Roots = { @"C:\common\Game", @"C:\workshop\content\570" },
        WorkshopRoots = { @"C:\workshop\content\570" },
    };
    var already = new InstallLayout.Walk
    {
        Key = "L|10",
        AppKeys = { "L|10" },
        Apps = { Acf("10", "Queued", "Queued", 4, "1") },
        Roots = { @"C:\Queued" },
    };
    var log = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["L|220"] = "9", ["L|400"] = "8", ["L|570"] = "7" };
    var plan = CatchUp.Reconcile(
        new[] { hl2, portal, ost, withWorkshop, already },
        key => log.TryGetValue(key, out var b) ? b : null,
        _ => false,
        new[] { "L|10" },
        queueExtraRootsOnDoneInstalls: true);
    Check(plan.QueueKeys.Count == 2 && plan.QueueKeys.Contains("L|571010") && plan.QueueKeys.Contains("L|570"),
        "queues the soundtrack and the game whose workshop was never walked, and nothing already done or already pending");
    Check(!plan.QueueKeys.Contains("L|220") && !plan.QueueKeys.Contains("L|400") && !plan.QueueKeys.Contains("L|10"), "done folders and an already pending key stay out");
    Check(plan.MarkComplete.Select(c => c.Key).OrderBy(k => k).SequenceEqual(new[] { "L|340", "L|380", "L|420" }),
        "HL2 episodes are marked complete through the shared folder");
    var run = new RunState { LastScheduledRunUtc = scheduled, LastRunCompletedUtc = finished, ActiveRun = RunKind.None, PendingTriggerKeys = { "L|10" }, HasLastKnownSteamState = true };
    var gameLog = new GameLog();
    gameLog.Steam["L|220"] = new GameLogEntry { BuildId = "9", Name = "Half-Life 2" };
    CatchUp.ApplyPlan(run, gameLog, plan);
    Check(run.LastScheduledRunUtc == scheduled && run.LastRunCompletedUtc == finished && run.ActiveRun == RunKind.None, "applying the plan leaves the schedule alone");
    Check(run.PendingTriggerKeys.Count == 3 && gameLog.Steam.ContainsKey("L|340") && gameLog.Steam["L|340"].BuildId == "3", "leftovers are queued and the episodes are recorded done");
}

static void LaunchPolicyRules()
{
    var v17 = new Version(2026, 11, 28, 17);
    var v01 = new Version(2026, 11, 29, 1);
    var v02 = new Version(2026, 11, 29, 2);
    Check(LaunchPolicy.Decide(v01, AppFlavor.SelfContained, v17, AppFlavor.SelfContained, null, null) == LaunchDecision.Upgrade, "newer than running -> stage");
    Check(LaunchPolicy.Decide(v01, AppFlavor.SelfContained, v01, AppFlavor.SelfContained, null, null) == LaunchDecision.Same, "same -> show window");
    Check(LaunchPolicy.Decide(v17, AppFlavor.SelfContained, v01, AppFlavor.SelfContained, null, null) == LaunchDecision.Older, "older -> refused");
    Check(LaunchPolicy.Decide(v01, AppFlavor.SelfContained, v17, AppFlavor.SelfContained, v02, AppFlavor.SelfContained) == LaunchDecision.Older, "a higher pending update wins over a launched copy");
    Check(LaunchPolicy.Decide(v02, AppFlavor.SelfContained, v17, AppFlavor.SelfContained, v01, AppFlavor.SelfContained) == LaunchDecision.Upgrade, "higher than the pending update -> stage (replaces it)");
    Check(LaunchPolicy.Decide(v02, AppFlavor.SelfContained, v17, AppFlavor.SelfContained, v02, AppFlavor.SelfContained) == LaunchDecision.Same, "same as the pending update -> nothing to do");
    Check(LaunchPolicy.DecideAgainstInstalled(v01, AppFlavor.SelfContained, null, AppFlavor.SelfContained) == LaunchDecision.Upgrade, "nothing installed -> install");
    Check(LaunchPolicy.DecideAgainstInstalled(v01, AppFlavor.SelfContained, v17, AppFlavor.SelfContained) == LaunchDecision.Upgrade, "older build running without the link -> install (it exits after its file)");
    Check(LaunchPolicy.DecideAgainstInstalled(v17, AppFlavor.SelfContained, v01, AppFlavor.SelfContained) == LaunchDecision.Older, "never install over a newer exe");
    Check(Versions.Format(v01) == "2026.11.29.01" && Versions.Parse("v2026.11.29.01") == v01, "padded format round trip");
}

static void InstanceLinkProtocol()
{
    var host = new FakeLinkHost { Running = new Version(2026, 11, 29, 1), Pending = new Version(2026, 11, 29, 2) };
    var hello = InstanceLink.ParseHello(InstanceLink.Handle("HELLO 2026.11.29.03", host));
    Check(hello != null && hello.Running == host.Running && hello.Pending == host.Pending && hello.Pid > 0
        && hello.RunningFlavor == AppFlavor.SelfContained && hello.PendingFlavor == AppFlavor.SelfContained, "HELLO reply round trip with flavors");
    host.Pending = null;
    host.RunningFlavor = AppFlavor.Framework;
    var none = InstanceLink.ParseHello(InstanceLink.Handle("HELLO 2026.11.29.03", host));
    Check(none?.Pending == null && none?.RunningFlavor == AppFlavor.Framework && none?.PendingFlavor == null, "no pending -> '-' and no pending flavor");
    var old = InstanceLink.ParseHello("VERSION 2026.11.28.20 - 1234");
    Check(old != null && old.Running == new Version(2026, 11, 28, 20) && old.Pending == null && old.Pid == 1234
        && old.RunningFlavor == AppFlavor.SelfContained && old.PendingFlavor == null, "a pre-flavor 4-token reply is self-contained");
    Check(InstanceLink.Handle("SHOW launched copy 2026.11.29.01", host) == "OK" && host.Shown == 1, "SHOW");
    host.Offer = OfferResult.Started;
    var reply = InstanceLink.Handle(@"STAGED 2026.11.29.03 C:\Users\b s\AppData\Local\SteamLZXTray\updates\2026.11.29.03", host);
    Check(InstanceLink.ParseOffer(reply) == OfferResult.Started, "STAGED reply " + reply);
    Check(host.OfferedVersion == new Version(2026, 11, 29, 3) && host.OfferedDir.EndsWith(@"updates\2026.11.29.03") && host.OfferedDir.Contains("b s"), "STAGED carries version and a dir with spaces");
    Check(InstanceLink.ParseOffer(InstanceLink.Handle("STAGED nonsense", host)) == OfferResult.Invalid, "bad STAGED is Invalid");
    Check(InstanceLink.ParseOffer("garbage") == OfferResult.Invalid && InstanceLink.ParseHello("garbage") == null, "garbage replies");
    Check(InstanceLink.Handle("FROB", host).StartsWith("ERROR"), "unknown request");
}

static void InstanceLinkPipe()
{
    string name = "lzxtest-" + Guid.NewGuid().ToString("N")[..12];
    var host = new FakeLinkHost { Running = new Version(2026, 11, 29, 1), Offer = OfferResult.AlreadyNewer };
    using var server = new InstanceLinkServer(name, host);
    InstanceLink.Hello? hello = null;
    for (int i = 0; i < 50 && hello == null; i++) { hello = InstanceLink.SayHello(name, new Version(2026, 11, 29, 2), TimeSpan.FromMilliseconds(200)); }
    Check(hello?.Running == host.Running, "HELLO over the pipe");
    var offer = InstanceLink.ParseOffer(InstanceLink.Request(name, "STAGED 2026.11.29.02 /tmp/x", TimeSpan.FromSeconds(2)));
    Check(offer == OfferResult.AlreadyNewer && host.OfferedVersion == new Version(2026, 11, 29, 2), "STAGED over the pipe: " + offer);
}

static void InstanceLinkAbsent()
{
    var reply = InstanceLink.SayHello("lzxtest-none-" + Guid.NewGuid().ToString("N")[..12], new Version(2026, 11, 29, 1), TimeSpan.FromMilliseconds(300));
    Check(reply == null, "no server -> null");
}

static string GuardDir()
{
    string dir = Path.Combine(Path.GetTempPath(), "lzxguard-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    return dir;
}

static void DataGuardOlderData()
{
    string dir = GuardDir();
    try
    {
        var running = new Version(2026, 11, 29, 1);
        DataGuard.Configure(dir, running);
        Check(DataGuard.NewerVersion == null && DataGuard.AllowWrite(Path.Combine(dir, "settings.json")), "no stamp (older builds) is compatible");
        DataGuard.StampCurrent();
        Check(DataGuard.ReadStamp(dir) == running, "stamped with the running version");
        File.WriteAllText(Path.Combine(dir, DataGuard.StampFileName), "2026.11.28.17");
        DataGuard.Configure(dir, running);
        Check(DataGuard.NewerVersion == null, "older stamp is fine");
        DataGuard.StampCurrent();
        Check(DataGuard.ReadStamp(dir) == running, "older stamp is raised");
        DataGuard.Configure(dir, new Version(2026, 11, 28, 17));
        DataGuard.StampCurrent();
        Check(DataGuard.ReadStamp(dir) == running, "a stamp is never lowered");
        DataGuard.Configure(dir, null);
        File.WriteAllText(Path.Combine(dir, DataGuard.StampFileName), "2099.01.01.01");
        Check(DataGuard.AllowWrite("x"), "dev build (no version): guard off");
    }
    finally { DataGuard.Configure(Path.GetTempPath(), null); Directory.Delete(dir, true); }
}

static void DataGuardNewerData()
{
    string dir = GuardDir();
    int raised = 0;
    Action<Version> onNewer = _ => raised++;
    DataGuard.NewerDataFound += onNewer;
    try
    {
        string settings = Path.Combine(dir, "settings.json");
        File.WriteAllText(settings, "{\"keep\": true}");
        File.WriteAllText(Path.Combine(dir, DataGuard.StampFileName), "2026.11.29.05");
        DataGuard.Configure(dir, new Version(2026, 11, 29, 1));
        Check(DataGuard.NewerVersion == new Version(2026, 11, 29, 5), "newer stamp detected");
        AtomicJson.Save(settings, new { keep = false });
        Check(File.ReadAllText(settings) == "{\"keep\": true}" && !File.Exists(settings + ".bak"), "settings.json untouched");
        Check(!DataGuard.AllowWrite(Path.Combine(dir, "skiplist")), "skip list refused too");
        DataGuard.StampCurrent();
        Check(DataGuard.ReadStamp(dir) == new Version(2026, 11, 29, 5), "the newer stamp is kept");
        Check(raised == 1, $"reported once, got {raised}");
    }
    finally { DataGuard.NewerDataFound -= onNewer; DataGuard.Configure(Path.GetTempPath(), null); Directory.Delete(dir, true); }
}

static void DataGuardHandoffNoFalseTrip()
{
    string dir = GuardDir();
    try
    {
        string state = Path.Combine(dir, "state.json");
        var oldV = new Version(2026, 11, 29, 1);
        var newV = new Version(2026, 11, 29, 2);
        // Old copy runs, parks, saves on exit (its stamp only).
        DataGuard.Configure(dir, oldV);
        DataGuard.StampCurrent();
        AtomicJson.Save(state, new { n = 1 });
        Check(File.Exists(state), "old copy writes before it exits");
        // The installer (new exe, not running mode) never stamps; the old copy is still allowed until it exits.
        Check(DataGuard.ReadStamp(dir) == oldV, "installer does not stamp");
        // New copy starts after the old one exited and stamps.
        DataGuard.Configure(dir, newV);
        Check(DataGuard.NewerVersion == null, "new copy sees older data");
        DataGuard.StampCurrent();
        AtomicJson.Save(state, new { n = 2 });
        Check(File.ReadAllText(state).Contains("2"), "new copy writes");
    }
    finally { DataGuard.Configure(Path.GetTempPath(), null); Directory.Delete(dir, true); }
}

static void LeftoverCleanupRules()
{
    string root = Path.Combine(Path.GetTempPath(), "lzxclean-" + Guid.NewGuid().ToString("N"));
    try
    {
        string install = Path.Combine(root, "Programs", "SteamLZXTray");
        string data = Path.Combine(root, "SteamLZXTray");
        string updates = Path.Combine(data, "updates");
        string extract = Path.Combine(root, "Temp", ".net", "SteamLZXTray");
        void Make(string path, int bytes = 10) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, new byte[bytes]); }

        Make(Path.Combine(install, "SteamLZXTray.exe"));
        Make(Path.Combine(install, "SteamLZXTray.exe.new"));
        Make(Path.Combine(install, "SteamLZXTray.exe.old"));
        Make(Path.Combine(install, "notes.txt"));
        Make(Path.Combine(updates, "2026.11.28.17", "SteamLZXTray.exe"));                // older download
        Make(Path.Combine(updates, "2026.11.28.19", "SteamLZXTray.exe"));                // the version now installed
        Make(Path.Combine(updates, "2026.11.28.19", "handoff.pending"));
        Make(Path.Combine(updates, "2026.11.29.01", "SteamLZXTray.exe"));                // newer, pending: keep
        Make(Path.Combine(updates, "2026.11.29.01", "handoff.pending"));
        Make(Path.Combine(updates, "2026.11.29.02", "SteamLZXTray.exe"));                // newer, waiting for the user: keep
        Make(Path.Combine(updates, "junk", "x.part"));
        Make(Path.Combine(updates, "stray.part"));
        foreach (var keep in new[] { "settings.json", "settings.json.bak", "state.json", "state.json.tmp", "gamelog.json", "skiplist", "data-version.txt", Path.Combine("logs", "SteamLZXTray.log") })
            Make(Path.Combine(data, keep));
        Make(Path.Combine(extract, "oldBuildA", "lib.dll"), 1000);
        Make(Path.Combine(extract, "oldBuildB", "lib.dll"), 1000);
        Make(Path.Combine(extract, "current", "lib.dll"), 1000);

        var r = LeftoverCleanup.Run(install, updates, extract, new Version(2026, 11, 28, 19), Path.Combine(extract, "current"));

        string[] gone = { Path.Combine(install, "SteamLZXTray.exe.new"), Path.Combine(install, "SteamLZXTray.exe.old"),
            Path.Combine(updates, "2026.11.28.17"), Path.Combine(updates, "2026.11.28.19"), Path.Combine(updates, "junk"),
            Path.Combine(updates, "stray.part"), Path.Combine(extract, "oldBuildA"), Path.Combine(extract, "oldBuildB") };
        foreach (var g in gone) Check(!File.Exists(g) && !Directory.Exists(g), "should be removed: " + g);
        string[] kept = { Path.Combine(install, "SteamLZXTray.exe"), Path.Combine(install, "notes.txt"),
            Path.Combine(updates, "2026.11.29.01", "handoff.pending"), Path.Combine(updates, "2026.11.29.02", "SteamLZXTray.exe"),
            Path.Combine(extract, "current", "lib.dll"), Path.Combine(data, "settings.json"), Path.Combine(data, "state.json.tmp"),
            Path.Combine(data, "skiplist"), Path.Combine(data, "gamelog.json"), Path.Combine(data, "data-version.txt"), Path.Combine(data, "logs", "SteamLZXTray.log") };
        foreach (var k in kept) Check(File.Exists(k), "should be kept: " + k);
        Check(r.Removed.Count == gone.Length && r.InUse == 0 && r.Bytes >= 2000, $"result: {r.Removed.Count} removed, {r.Bytes} bytes, {r.InUse} in use");
        Check(Directory.GetDirectories(extract).All(d => !Path.GetFileName(d).Contains(".del-")), "no renamed-aside folders left");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}

static void ExtractFolderToKeep()
{
    string root = Path.Combine(Path.GetTempPath(), "lzxextract-" + Guid.NewGuid().ToString("N"));
    try
    {
        // A fake single-file exe: host bytes, the 8-byte header offset + bundle signature (split across a 1 MB read
        // boundary), more payload, then the header: major, minor, file count, bundle ID.
        byte[] sig = { 0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
                       0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae };
        Directory.CreateDirectory(root);
        string exe = Path.Combine(root, "SteamLZXTray.exe");
        using (var w = new BinaryWriter(File.Create(exe)))
        {
            w.Write(new byte[(1 << 20) - 8 - 10]);
            long offsetPos = w.BaseStream.Position;
            w.Write(0L);
            w.Write(sig);
            w.Write(new byte[5000]);
            long header = w.BaseStream.Position;
            w.Write(6u); w.Write(0u); w.Write(227); w.Write("NytCdyC-PueK");
            w.BaseStream.Position = offsetPos;
            w.Write(header);
        }
        Check(LeftoverCleanup.BundleId(exe) == "NytCdyC-PueK", "bundle ID read from the exe: " + LeftoverCleanup.BundleId(exe));
        string plain = Path.Combine(root, "plain.exe");
        File.WriteAllBytes(plain, new byte[4096]);
        Check(LeftoverCleanup.BundleId(plain) == null, "a non-bundle exe has no bundle ID");
        Check(LeftoverCleanup.BundleId(Path.Combine(root, "missing.exe")) == null, "a missing exe has no bundle ID");

        string extract = Path.Combine(root, ".net", "SteamLZXTray");
        foreach (var (name, age) in new[] { ("Odlz0hL85ElB", 30), ("NytCdyC-PueK", 20), ("newestOther", 10) })
        {
            var d = Directory.CreateDirectory(Path.Combine(extract, name));
            File.WriteAllBytes(Path.Combine(d.FullName, "lib.dll"), new byte[100]);
            d.CreationTimeUtc = DateTime.UtcNow.AddMinutes(-age);
        }

        Check(LeftoverCleanup.KeepExtractDir(extract, "NytCdyC-PueK", Path.Combine(extract, "newestOther")) == Path.Combine(extract, "NytCdyC-PueK"),
            "the bundle ID wins over everything else");
        Check(LeftoverCleanup.KeepExtractDir(extract, null, Path.Combine(extract, "Odlz0hL85ElB")) == Path.Combine(extract, "Odlz0hL85ElB"),
            "without a bundle ID, the folder a loaded library came from");
        Check(LeftoverCleanup.KeepExtractDir(extract, null, null) == Path.Combine(extract, "newestOther"), "otherwise the newest folder");
        Check(LeftoverCleanup.KeepExtractDir(Path.Combine(root, "none"), null, null) == null, "no extraction folder at all");

        // End to end: exactly one folder (the running build's) is left.
        string install = Path.Combine(root, "Programs"), updates = Path.Combine(root, "updates");
        LeftoverCleanup.Run(install, updates, extract, new Version(2026, 11, 29, 1), LeftoverCleanup.KeepExtractDir(extract, LeftoverCleanup.BundleId(exe), null));
        var left = Directory.GetDirectories(extract).Select(Path.GetFileName).ToArray();
        Check(left.Length == 1 && left[0] == "NytCdyC-PueK", "left after cleanup: " + string.Join(", ", left));
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}


static void LaunchPolicyFlavorSwitch()
{
    var v19 = new Version(2026, 11, 28, 19);
    var v20 = new Version(2026, 11, 28, 20);
    var v01 = new Version(2026, 12, 3, 1);
    var sc = AppFlavor.SelfContained;
    var fw = AppFlavor.Framework;

    Check(LaunchPolicy.Decide(v01, fw, v01, sc, null, null) == LaunchDecision.SwitchFlavor, "same version, other flavor -> switch");
    Check(LaunchPolicy.Decide(v01, sc, v01, fw, null, null) == LaunchDecision.SwitchFlavor, "switch works in both directions");
    Check(LaunchPolicy.Decide(v01, sc, v01, sc, null, null) == LaunchDecision.Same, "same version, same flavor -> show window");
    Check(LaunchPolicy.Decide(v01, fw, v20, sc, null, null) == LaunchDecision.Upgrade, "newer version of the other flavor is an upgrade (and a switch)");
    Check(LaunchPolicy.Decide(v20, fw, v01, sc, null, null) == LaunchDecision.Older, "older of the other flavor is still refused");
    Check(LaunchPolicy.Decide(v01, fw, v20, sc, v01, sc) == LaunchDecision.SwitchFlavor, "same as pending version, other flavor than the pending one -> switch (replaces it)");
    Check(LaunchPolicy.Decide(v01, sc, v20, sc, v01, sc) == LaunchDecision.Same, "same as pending version and flavor -> nothing to do");
    Check(LaunchPolicy.Decide(v20, fw, v20, sc, v01, sc) == LaunchDecision.Older, "older than a pending update, even of the other flavor, is refused");

    Check(LaunchPolicy.DecideAgainstInstalled(v01, fw, v01, sc) == LaunchDecision.SwitchFlavor, "nothing running: same version, other flavor -> install");
    Check(LaunchPolicy.DecideAgainstInstalled(v01, sc, v01, sc) == LaunchDecision.Same, "nothing running: same version, same flavor -> show");
    Check(LaunchPolicy.DecideAgainstInstalled(v19, fw, v01, sc) == LaunchDecision.Older, "nothing running: never install an older flavor over a newer exe");
    Check(Flavors.Prefer(v01, fw, v01, sc) && !Flavors.Prefer(v01, sc, v01, sc) && !Flavors.Prefer(v20, fw, v01, sc), "Prefer: other flavor at the same version, not the same flavor, not an older version");
}

static void ReleaseAssetSums()
{
    Check(Flavors.ReleaseExeName(AppFlavor.SelfContained) == "SteamLZXTray-withframework.exe", "self-contained app asset is withframework, not the installer");
    Check(Flavors.ReleaseExeName(AppFlavor.Framework) == "SteamLZXTray-noframework.exe", "noframework asset name");
    Check(Flavors.InstallerExe == "SteamLZXTray.exe" && Flavors.IsInstallerAsset("SteamLZXTray.exe")
        && Flavors.IsInstallerAsset("steamlzxtray.exe") && !Flavors.IsInstallerAsset("SteamLZXTray-withframework.exe"),
        "SteamLZXTray.exe is the installer asset, not a flavor");
    string sums = """
        aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899  SteamLZXTray.exe
        1111222233334444555566667777888811112222333344445555666677778888  SteamLZXTray-noframework.exe
        2222333344445555666677778888999922223333444455556666777788889999  SteamLZXTray-withframework.exe
        9999aaaabbbbcccc9999aaaabbbbcccc9999aaaabbbbcccc9999aaaabbbbcccc  SteamLZXTray-2026.12.03.01-win-x64.zip
        """;
    Check(Flavors.HashOf(sums, "SteamLZXTray.exe") == "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899", "hash of the installer exe");
    Check(Flavors.HashOf(sums, "SteamLZXTray-withframework.exe") == "2222333344445555666677778888999922223333444455556666777788889999", "hash of the withframework exe");
    Check(Flavors.HashOf(sums, "SteamLZXTray-noframework.exe") == "1111222233334444555566667777888811112222333344445555666677778888", "hash of the noframework exe, not the other one");
    Check(Flavors.HashOf(sums, "missing.exe") == null, "unknown name");
    Check(Flavors.HashOf("deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef *SteamLZXTray-noframework.exe\n", "SteamLZXTray-noframework.exe")
        == "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef", "GNU binary-mode *filename");
    Check(Flavors.LocalSums("AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899")
        == "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899  SteamLZXTray.exe\n", "staged sums always use the install name");
    Check(Flavors.Parse(null) == AppFlavor.SelfContained && Flavors.Parse("") == AppFlavor.SelfContained
        && Flavors.Parse("flavor=selfcontained") == AppFlavor.SelfContained
        && Flavors.Parse("flavor=withframework") == AppFlavor.SelfContained
        && Flavors.Parse("flavor=noframework") == AppFlavor.Framework
        && Flavors.Parse("noframework") == AppFlavor.Framework
        && Flavors.Parse("flavor=noframework; other") == AppFlavor.Framework, "flavor stamps, including Comments-style flavor=");
    Check(Flavors.EveryReleaseExes.SequenceEqual(new[]
    {
        "SteamLZXTray.exe", "SteamLZXTray-withframework.exe", "SteamLZXTray-noframework.exe",
    }), "every release ships the installer and both current flavor names, not a retired framework.exe alias");
    string withExtra = sums.TrimEnd() + "\ncccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc  SteamLZXTray-framework.exe\n";
    Check(Flavors.HashOf(withExtra, "SteamLZXTray-noframework.exe") == "1111222233334444555566667777888811112222333344445555666677778888"
        && Flavors.HashOf(withExtra, "SteamLZXTray.exe") == "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899"
        && Flavors.HashOf(withExtra, "SteamLZXTray-framework.exe") == "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "a SHA256SUMS line for a file that is not on the release is ignored when looking up a present file");
}

static void ReleaseAssetNameFallbackAndFlavorAlias()
{
    const string instHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string newHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string oldHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    const string wfHash = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    string both = instHash + "  SteamLZXTray.exe\n" + wfHash + "  SteamLZXTray-withframework.exe\n"
        + newHash + "  SteamLZXTray-noframework.exe\n" + oldHash + "  SteamLZXTray-framework.exe\n";
    string onlyOld = instHash + "  SteamLZXTray.exe\n" + oldHash + "  SteamLZXTray-framework.exe\n";
    string onlyNew = instHash + "  SteamLZXTray.exe\n" + newHash + "  SteamLZXTray-noframework.exe\n";

    Check(Flavors.PickReleaseExe(AppFlavor.SelfContained, new[] { "SteamLZXTray-noframework.exe", "SteamLZXTray.exe", "SteamLZXTray-withframework.exe", "SHA256SUMS.txt" })
        == "SteamLZXTray-withframework.exe", "self-contained picks withframework, never the installer, even when the installer is listed first");
    Check(Flavors.PickReleaseExe(AppFlavor.SelfContained, new[] { "SteamLZXTray.exe", "SHA256SUMS.txt", "SteamLZXTray-noframework.exe" }) == null,
        "self-contained does not treat the installer as its update");
    Check(Flavors.PickReleaseExe(AppFlavor.Framework, new[] { "SteamLZXTray.exe", "SteamLZXTray-framework.exe", "SteamLZXTray-noframework.exe" })
        == "SteamLZXTray-noframework.exe", "with both names present, only the noframework name is a flavor asset");
    Check(Flavors.PickReleaseExe(AppFlavor.Framework, new[] { "SteamLZXTray.exe", "SteamLZXTray-framework.exe", "SHA256SUMS.txt" }) == null,
        "the updater does not look up the retired SteamLZXTray-framework.exe asset name");
    Check(Flavors.PickReleaseExe(AppFlavor.Framework, new[] { "SteamLZXTray.exe", "SteamLZXTray-noframework.exe" })
        == "SteamLZXTray-noframework.exe", "the updater finds the new name");
    Check(Flavors.PickReleaseExe(AppFlavor.Framework, new[] { "SteamLZXTray.exe", "SHA256SUMS.txt" }) == null,
        "noframework does not treat the installer as its flavor asset");
    Check(Flavors.HashOf(both, "SteamLZXTray-noframework.exe") == newHash && Flavors.HashOf(both, "SteamLZXTray-framework.exe") == oldHash,
        "SHA256SUMS can list both names; HashOf returns the matching line");
    Check(Flavors.HashOf(onlyOld, "SteamLZXTray-noframework.exe") == null && Flavors.HashOf(onlyOld, "SteamLZXTray-framework.exe") == oldHash,
        "a release that only has the old name still hashes under that name");
    Check(Flavors.HashOf(onlyNew, "SteamLZXTray-framework.exe") == null && Flavors.HashOf(onlyNew, "SteamLZXTray-noframework.exe") == newHash,
        "a release that only has the new name has no old-name hash");
    Check(Flavors.ReleaseExeNames(AppFlavor.SelfContained).SequenceEqual(new[] { "SteamLZXTray-withframework.exe" }),
        "app updater lookup for withframework is only that name, never the installer");
    Check(Flavors.ReleaseExeNames(AppFlavor.Framework).SequenceEqual(new[] { "SteamLZXTray-noframework.exe" }),
        "noframework lookup is only the current name");

    Check(Flavors.Format(AppFlavor.Framework) == "noframework", "this build writes the noframework stamp");
    Check(Flavors.Format(AppFlavor.SelfContained) == "withframework", "this build writes the withframework stamp");
    Check(Flavors.Parse("framework") == AppFlavor.Framework
        && Flavors.Parse("flavor=framework") == AppFlavor.Framework
        && Flavors.Parse("flavor=framework; other") == AppFlavor.Framework
        && Flavors.Parse("noframework") == AppFlavor.Framework
        && Flavors.Parse("flavor=noframework") == AppFlavor.Framework
        && Flavors.Parse("framework-dependent") == AppFlavor.Framework,
        "old framework stamp and new noframework stamp are the same flavor");
    Check(Flavors.Parse("selfcontained") == AppFlavor.SelfContained
        && Flavors.Parse("flavor=selfcontained") == AppFlavor.SelfContained
        && Flavors.Parse("withframework") == AppFlavor.SelfContained
        && Flavors.Parse("flavor=withframework") == AppFlavor.SelfContained,
        "old selfcontained stamp and new withframework stamp are the same flavor");
    Check(Flavors.Parse("framework") == Flavors.Parse("noframework"), "alias equality");
    var fw = AppFlavor.Framework;
    var sc = AppFlavor.SelfContained;
    var v05 = new Version(2026, 12, 3, 5);
    Check(LaunchPolicy.Decide(v05, fw, v05, fw, null, null) == LaunchDecision.Same,
        "same version, same flavor enum (whether the peer stamped framework or noframework) -> show window, not a switch");
    Check(LaunchPolicy.Decide(v05, fw, v05, sc, null, null) == LaunchDecision.SwitchFlavor, "self-contained vs noframework is still a flavor switch");
    Check(!Flavors.Prefer(v05, fw, v05, fw) && Flavors.Prefer(v05, fw, v05, sc), "Prefer treats the two stamps as the same flavor, not a switch");

    var helloOld = InstanceLink.ParseHello("VERSION 2026.12.03.04 - 1234 framework -");
    var helloNew = InstanceLink.ParseHello("VERSION 2026.12.03.05 - 1234 noframework -");
    var helloScOld = InstanceLink.ParseHello("VERSION 2026.11.28.20 - 1234");
    var helloWf = InstanceLink.ParseHello("VERSION 2026.12.03.07 - 1234 withframework -");
    Check(helloOld != null && helloNew != null
        && helloOld.RunningFlavor == AppFlavor.Framework && helloNew.RunningFlavor == AppFlavor.Framework,
        "pipe/HELLO: old framework token and new noframework token both parse as the noframework flavor");
    Check(helloScOld != null && helloScOld.RunningFlavor == AppFlavor.SelfContained
        && helloWf != null && helloWf.RunningFlavor == AppFlavor.SelfContained,
        "pipe/HELLO: a pre-flavor VERSION line, and withframework, both parse as withframework / self-contained");
}

static ReleaseAssetList TestRelease(string tag, bool draft = false, bool pre = false, params string[] names) =>
    new()
    {
        Tag = tag,
        Version = Versions.Parse(tag),
        Draft = draft,
        Prerelease = pre,
        AssetNames = names.ToList(),
        AssetUrls = names.ToDictionary(n => n, n => "https://example.invalid/" + n, StringComparer.OrdinalIgnoreCase),
    };

static void ReleaseCrawlRules()
{
    const string inst = "SteamLZXTray.exe";
    const string wf = "SteamLZXTray-withframework.exe";
    const string nf = "SteamLZXTray-noframework.exe";
    const string old = "SteamLZXTray-framework.exe";
    const string sums = "SHA256SUMS.txt";
    var v20 = new Version(2026, 11, 28, 20);
    var sc = AppFlavor.SelfContained;
    var fw = AppFlavor.Framework;

    var pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, nf, sums),
        TestRelease("v2026.12.03.06", false, false, wf, nf, sums),
    }, v20, sc);
    Check(pick != null && pick.Tag == "v2026.12.03.06" && pick.ExeName == wf,
        "latest missing withframework falls back to an older still-newer release that has it, not to the installer");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, sums),
        TestRelease("v2026.11.28.20", false, false, wf, sums),
    }, v20, sc);
    Check(pick != null && pick.Tag == "v2026.12.03.07" && pick.ExeName == inst,
        "when no newer release has the flavor, fall back to the installer on the newest still-newer release");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, wf, nf, sums),
    }, v20, sc);
    Check(pick != null && pick.ExeName == wf, "never pick the installer when the flavor asset is present");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.11.28.19", false, false, inst, wf, nf, sums),
    }, v20, sc);
    Check(pick == null, "never pick a version older than or equal to the running copy");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.08", true, false, wf, sums),
        TestRelease("v2026.12.03.07", false, true, wf, sums),
        TestRelease("v2026.12.03.06", false, false, inst, sums),
    }, v20, sc);
    Check(pick != null && pick.Tag == "v2026.12.03.06" && pick.ExeName == inst,
        "drafts and prereleases are skipped; installer fallback uses a remaining published release");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, old, sums),
    }, v20, fw);
    Check(pick != null && pick.ExeName == inst, "noframework no longer treats the retired framework.exe name as its flavor asset; falls back to the installer");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, sums),
        TestRelease("v2026.12.03.05", false, false, wf, sums),
    }, v20, sc, required: new Version(2026, 12, 3, 7));
    Check(pick != null && pick.Tag == "v2026.12.03.07" && pick.ExeName == inst,
        "RequiredVersion skips a flavor asset below the floor and may fall back to a new enough installer");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.06", false, false, inst, sums),
    }, v20, sc, required: new Version(2026, 12, 3, 7));
    Check(pick == null, "an installer older than RequiredVersion is not used");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, sums),
        TestRelease("v2026.12.03.08", false, false, inst, sums),
    }, v20, sc);
    Check(pick != null && pick.Tag == "v2026.12.03.08", "installer fallback picks the newest eligible release");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, wf, sums), // flavor present but no sums? wait, sums included
    }, v20, sc);
    Check(pick != null && pick.ExeName == wf, "sanity: flavor+sums on latest is chosen");

    pick = ReleaseCrawl.Pick(new[]
    {
        TestRelease("v2026.12.03.07", false, false, inst, wf), // no SHA256SUMS
    }, v20, sc);
    Check(pick == null, "a release without SHA256SUMS.txt is not chosen, even with a flavor or installer exe");

    Check(ReleaseCrawl.NextPageUrl("<https://api.github.com/repos/bstone108/SteamLZXTray/releases?page=2>; rel=\"next\", <https://api.github.com/repos/bstone108/SteamLZXTray/releases?page=1>; rel=\"prev\"")
        == "https://api.github.com/repos/bstone108/SteamLZXTray/releases?page=2", "Link rel=next is parsed");
    Check(ReleaseCrawl.NextPageUrl("<https://api.github.com/repos/bstone108/SteamLZXTray/releases?page=2>; rel=\"last\"") == null,
        "a Link without rel=next yields no page");
}

static void SharedAssetNamesAndInstallerFallback()
{
    string dir = AppContext.BaseDirectory;
    string txtPath = Path.Combine(dir, "AssetNames.txt");
    string hPath = Path.Combine(dir, "asset-names.h");
    Check(File.Exists(txtPath) && File.Exists(hPath), "AssetNames.txt and asset-names.h are copied next to the test exe");
    var fromTxt = new Dictionary<string, string>();
    foreach (var raw in File.ReadAllLines(txtPath))
    {
        string line = raw.Trim();
        if (line.Length == 0 || line[0] == '#' || !line.Contains('=')) continue;
        var parts = line.Split('=', 2);
        fromTxt[parts[0].Trim()] = parts[1].Trim();
    }
    Check(fromTxt["InstallerExe"] == AssetNames.InstallerExe
        && fromTxt["WithFrameworkExe"] == AssetNames.WithFrameworkExe
        && fromTxt["FrameworkExe"] == AssetNames.FrameworkExe
        && fromTxt["SumsName"] == AssetNames.SumsName
        && !fromTxt.ContainsKey("LegacyFrameworkExe"),
        "generated C# AssetNames matches src/AssetNames.txt and does not include a retired framework.exe alias");
    Check(Flavors.InstallerExe == AssetNames.InstallerExe
        && Flavors.WithFrameworkExe == AssetNames.WithFrameworkExe
        && Flavors.FrameworkExe == AssetNames.FrameworkExe,
        "Flavors aliases the shared names, so a rename in AssetNames.txt updates the app updater");
    string header = File.ReadAllText(hPath);
    foreach (var kv in fromTxt)
        Check(header.Contains("#define SLZX_" + kv.Key + " \"" + kv.Value + "\""),
            "asset-names.h defines SLZX_" + kv.Key + " from the same file");

    // The installer's own candidate logic is tested in C (installer/tests/release_logic_tests.c, run by the build).
    string logicH = Path.Combine(dir, "release_logic.h");
    Check(File.Exists(logicH) && File.ReadAllText(logicH).Contains("#define EXIT_NOTHING_TO_INSTALL " + UpdateHandoff.NothingToInstallExitCode),
        "installer/release_logic.h uses the same nothing-to-install exit code as the app");
}

static ReleaseAssetList TestReleaseIds(string tag, params (string Name, long Id)[] assets) =>
    new()
    {
        Tag = tag,
        Version = Versions.Parse(tag),
        AssetNames = assets.Select(a => a.Name).ToList(),
        AssetUrls = assets.ToDictionary(a => a.Name, a => "https://example.invalid/" + tag + "/" + a.Name, StringComparer.OrdinalIgnoreCase),
        AssetIds = assets.ToDictionary(a => a.Name, a => a.Id, StringComparer.OrdinalIgnoreCase),
    };

static void ReleaseCandidatesFallBack()
{
    const string inst = "SteamLZXTray.exe", wf = "SteamLZXTray-withframework.exe", nf = "SteamLZXTray-noframework.exe", sums = "SHA256SUMS.txt";
    var running = new Version(2026, 12, 4, 1);
    var feed = new[]
    {
        TestRelease("v2026.12.04.03", false, false, inst, wf, nf, sums),
        TestRelease("v2026.12.04.05", false, false, inst, wf, nf, sums),
        TestRelease("v2026.12.04.04", false, false, inst, wf, sums),
        TestRelease("v2026.12.04.01", false, false, inst, wf, nf, sums),
        TestRelease("v2026.12.04.06", true, false, inst, wf, nf, sums),
    };
    var c = ReleaseCrawl.Candidates(feed, running, AppFlavor.Framework);
    Check(string.Join(" ", c.Select(p => p.Tag + (p.IsInstaller ? "/inst" : ""))) ==
          "v2026.12.04.05 v2026.12.04.03 v2026.12.04.05/inst v2026.12.04.04/inst v2026.12.04.03/inst",
        "noframework: own flavor newest first, then installers newest first: " + string.Join(" ", c.Select(p => p.Tag + (p.IsInstaller ? "/inst" : ""))));
    Check(ReleaseCrawl.Pick(feed, running, AppFlavor.Framework)!.Tag == "v2026.12.04.05", "Pick is the first candidate");

    // The newest release is broken for this flavor: the next candidate is the older still-newer release.
    var skips = new UpdateSkipList();
    skips.Add(UpdateSkipList.AssetKey("v2026.12.04.05", nf, 0), "SHA256 mismatch");
    c = ReleaseCrawl.Candidates(feed, running, AppFlavor.Framework, null, skips.Skips);
    Check(c[0].Tag == "v2026.12.04.03" && !c[0].IsInstaller, "broken newest flavor asset falls back to the older still-newer release");
    // Every flavor asset broken: the installer comes next, and an installer with nothing to install is skipped too.
    skips.Add(UpdateSkipList.AssetKey("v2026.12.04.03", nf, 0), "404");
    skips.Add(UpdateSkipList.NothingToInstallKey("v2026.12.04.05"), "nothing to install");
    c = ReleaseCrawl.Candidates(feed, running, AppFlavor.Framework, null, skips.Skips);
    Check(c.Count == 2 && c[0].IsInstaller && c[0].Tag == "v2026.12.04.04", "then the installer of the newest release not known to have nothing to install");
    Check(ReleaseCrawl.Candidates(feed, new Version(2026, 12, 4, 5), AppFlavor.Framework).Count == 0, "nothing at or below the running version");
    c = ReleaseCrawl.Candidates(feed, running, AppFlavor.SelfContained, new Version(2026, 12, 4, 4));
    Check(c.All(p => p.Version >= new Version(2026, 12, 4, 4)), "never below a required version");
}

static void UpdateSkipListRules()
{
    var rel = TestReleaseIds("v2026.12.04.05", ("SteamLZXTray-noframework.exe", 111), ("SteamLZXTray.exe", 222), ("SHA256SUMS.txt", 333));
    var running = new Version(2026, 12, 4, 4);
    var picks = ReleaseCrawl.Candidates(new[] { rel }, running, AppFlavor.Framework);
    Check(picks.Count == 2 && picks[0].AssetId == 111 && picks[1].AssetId == 222, "candidates carry the asset id");

    var skips = new UpdateSkipList();
    Check(skips.Add(UpdateSkipList.AssetKey("v2026.12.4.5", "SteamLZXTray-noframework.exe", 111), "bad hash"), "added once");
    Check(!skips.Add(UpdateSkipList.AssetKey("v2026.12.04.05", "steamlzxtray-noframework.exe", 111), "again"), "keys ignore tag padding and name case");
    Check(skips.Skips(picks[0]) && !skips.Skips(picks[1]), "the broken flavor asset is skipped, the installer is not");

    var reuploaded = TestReleaseIds("v2026.12.04.05", ("SteamLZXTray-noframework.exe", 999), ("SHA256SUMS.txt", 333));
    Check(!skips.Skips(ReleaseCrawl.Candidates(new[] { reuploaded }, running, AppFlavor.Framework)[0]), "a re-uploaded asset (new id) is tried again");

    skips.Add(UpdateSkipList.NothingToInstallKey("v2026.12.04.05"), "nothing to install");
    Check(skips.Skips(picks[1]), "an installer that had nothing to install is not relaunched for the same release");
    var newer = TestReleaseIds("v2026.12.04.06", ("SteamLZXTray.exe", 444), ("SHA256SUMS.txt", 555));
    Check(!skips.Skips(ReleaseCrawl.Candidates(new[] { newer }, running, AppFlavor.Framework)[0]), "a newer release's installer is tried");

    string path = Path.Combine(Path.GetTempPath(), "slzx-skip-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        skips.Save(path);
        var loaded = UpdateSkipList.Load(path);
        Check(loaded.Entries.Count == 2 && loaded.Skips(picks[0]) && loaded.Skips(picks[1]), "the skip list survives a restart");
        Check(loaded.PruneAtOrBelow(new Version(2026, 12, 4, 5)) == 2 && loaded.Entries.Count == 0, "entries at or below the running version are dropped");
        Check(UpdateSkipList.Load(path + ".missing").Entries.Count == 0, "a missing file is an empty list");
    }
    finally { foreach (var f in new[] { path, path + ".bak", path + ".tmp" }) try { File.Delete(f); } catch { } }
}

static void UpdatePathBruteForce()
{
    const string inst = "SteamLZXTray.exe", wf = "SteamLZXTray-withframework.exe", nf = "SteamLZXTray-noframework.exe", sums = "SHA256SUMS.txt";
    var rng = new Random(20261204);
    int runs = 0;
    for (int iter = 0; iter < 5000; iter++)
    {
        int n = rng.Next(1, 8);
        var feed = new List<ReleaseAssetList>();
        var broken = new HashSet<string>();
        long id = 1;
        for (int r = 1; r <= n; r++)
        {
            var names = new[] { sums, inst, wf, nf }.Where(_ => rng.Next(5) != 0).ToArray();
            string tag = $"v2026.12.04.{r:00}";
            var rel = TestReleaseIds(tag, names.Select(x => (x, id++)).ToArray());
            feed.Add(new ReleaseAssetList
            {
                Tag = rel.Tag, Version = rel.Version, AssetNames = rel.AssetNames, AssetUrls = rel.AssetUrls, AssetIds = rel.AssetIds,
                Draft = rng.Next(12) == 0, Prerelease = rng.Next(12) == 0,
            });
            foreach (var x in names) if (rng.Next(6) == 0) broken.Add(tag + "|" + x);
        }
        var flavor = rng.Next(2) == 0 ? AppFlavor.Framework : AppFlavor.SelfContained;
        string want = flavor == AppFlavor.Framework ? nf : wf;
        bool Usable(ReleaseAssetList r, string name) => !r.Draft && !r.Prerelease && r.Version != null && r.AssetNames.Contains(name)
            && r.AssetNames.Contains(sums) && !broken.Contains(r.Tag + "|" + name) && !broken.Contains(r.Tag + "|" + sums);
        var running = new Version(2026, 12, 4, rng.Next(0, n + 1));
        var skips = new UpdateSkipList();
        var launched = new HashSet<string>();
        for (int check = 0; ; check++)
        {
            Check(check < 40, "update checks never settle");
            var cands = ReleaseCrawl.Candidates(feed, running, flavor, null, skips.Skips);
            ReleasePick? got = null;
            foreach (var c in cands)
            {
                var rel = feed.First(r => r.Tag == c.Tag);
                if (Usable(rel, c.ExeName)) { got = c; break; }
                skips.Add(UpdateSkipList.AssetKey(c.Tag, c.ExeName, c.AssetId), "broken"); // 404 or bad hash: remembered
            }
            if (got == null) break; // nothing usable this check: waits for a newer release
            Check(got.Version > running, "never installs at or below the running copy");
            if (!got.IsInstaller) { running = got.Version; continue; }
            Check(launched.Add(got.Tag), "an installer that had nothing to install is not relaunched for the same release");
            // The native installer (tested in C) installs a usable newer build of the kept flavor if one exists, else exits 3.
            var best = feed.Where(r => r.Version > running && Usable(r, want)).OrderByDescending(r => r.Version).FirstOrDefault();
            if (best != null) running = best.Version!;
            else skips.Add(UpdateSkipList.NothingToInstallKey(got.Tag), "nothing to install");
        }
        var newestUsable = feed.Where(r => Usable(r, want)).Select(r => r.Version!).DefaultIfEmpty(new Version(0, 0, 0, 0)).Max()!;
        Check(running >= newestUsable, $"ended at {running} although {newestUsable} is usable");
        runs++;
    }
    Check(runs == 5000, "all runs finished");
}

static void ReleaseAssetIdsParsed()
{
    string json = """
    [{"tag_name":"v2026.12.04.05","draft":false,"prerelease":false,"author":{"id":1,"name":"x"},
      "assets":[{"id":832690443,"name":"SHA256SUMS.txt","uploader":{"id":5},"browser_download_url":"https://e/s"},
                {"id":832690444,"name":"SteamLZXTray-noframework.exe","browser_download_url":"https://e/n"},
                {"name":"no-id.txt","browser_download_url":"https://e/x"}]}]
    """;
    var r = ReleaseCrawl.ParsePage(json).Single();
    Check(r.AssetIds["SteamLZXTray-noframework.exe"] == 832690444 && r.AssetIds["SHA256SUMS.txt"] == 832690443 && !r.AssetIds.ContainsKey("no-id.txt"),
        "asset ids are the asset's own id, not a nested uploader id");
    Check(ReleaseCrawl.Pick(new[] { r }, new Version(2026, 12, 4, 4), AppFlavor.Framework)!.AssetId == 832690444, "the pick carries the id");
}

static void ResumableDownloadRules()
{
    var payload = new byte[600_000];
    new Random(7).NextBytes(payload);
    string dir = Path.Combine(Path.GetTempPath(), "slzx-dl-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        Func<int, TimeSpan> fast = _ => TimeSpan.FromMilliseconds(10);

        // 1. The connection drops twice mid-file: the download resumes with Range and the file is complete and exact.
        using (var srv = new TestFileServer(payload) { DropAfterBytes = n => n <= 2 ? 200_000 : int.MaxValue })
        {
            string dest = Path.Combine(dir, "a.exe");
            bool resumed = ResumableDownload.ToFileAsync(http, srv.Url, dest, "a.1", true, TimeSpan.FromSeconds(5), 5, fast).GetAwaiter().GetResult();
            Check(resumed && srv.RangeRequests >= 2 && File.ReadAllBytes(dest).AsSpan().SequenceEqual(payload),
                $"dropped connections resume and complete (requests {srv.Requests}, ranged {srv.RangeRequests})");
            Check(!File.Exists(Path.Combine(dir, "a.1.part")), "the .part is renamed into place");
        }

        // 2. A slow link that keeps delivering takes far longer than the silence limit and still completes.
        using (var srv = new TestFileServer(payload) { TrickleChunk = 30_000, TrickleDelayMs = 60 })
        {
            string dest = Path.Combine(dir, "b.exe");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ResumableDownload.ToFileAsync(http, srv.Url, dest, "b.1", true, TimeSpan.FromMilliseconds(400), 3, fast).GetAwaiter().GetResult();
            Check(sw.ElapsedMilliseconds > 800 && File.ReadAllBytes(dest).AsSpan().SequenceEqual(payload),
                $"no total time limit: {sw.ElapsedMilliseconds} ms with a 400 ms silence limit");
        }

        // 3. A leftover .part from an earlier check is continued, not restarted.
        using (var srv = new TestFileServer(payload))
        {
            string dest = Path.Combine(dir, "c.exe");
            File.WriteAllBytes(Path.Combine(dir, "c.1.part"), payload.AsSpan(0, 250_000).ToArray());
            bool resumed = ResumableDownload.ToFileAsync(http, srv.Url, dest, "c.1", true, TimeSpan.FromSeconds(5), 3, fast).GetAwaiter().GetResult();
            Check(resumed && srv.RangeRequests == 1 && srv.Requests == 1 && File.ReadAllBytes(dest).AsSpan().SequenceEqual(payload),
                "a leftover .part continues with one Range request");
        }

        // 4. Non-resumable files (SHA256SUMS) ignore a leftover .part.
        using (var srv = new TestFileServer(payload))
        {
            string dest = Path.Combine(dir, "d.txt");
            File.WriteAllBytes(Path.Combine(dir, "d.part"), new byte[] { 1, 2, 3 });
            bool resumed = ResumableDownload.ToFileAsync(http, srv.Url, dest, "d", false, TimeSpan.FromSeconds(5), 3, fast).GetAwaiter().GetResult();
            Check(!resumed && srv.RangeRequests == 0 && File.ReadAllBytes(dest).AsSpan().SequenceEqual(payload), "non-resumable downloads start fresh");
        }

        // 5. A 404 is thrown at once with its status (the updater moves to the next candidate and remembers it).
        using (var srv404 = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            srv404.Start();
            int port = ((System.Net.IPEndPoint)srv404.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                using var cl = await srv404.AcceptTcpClientAsync();
                var st = cl.GetStream();
                var rd = new StreamReader(st, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
                while (!string.IsNullOrEmpty(await rd.ReadLineAsync())) { }
                await st.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            });
            System.Net.HttpStatusCode? status = null;
            try { ResumableDownload.ToFileAsync(http, $"http://127.0.0.1:{port}/x", Path.Combine(dir, "e.exe"), "e", true, TimeSpan.FromSeconds(5), 3, fast).GetAwaiter().GetResult(); }
            catch (HttpRequestException ex) { status = ex.StatusCode; }
            Check(status == System.Net.HttpStatusCode.NotFound, "404 surfaces as HttpRequestException(NotFound): " + status);
        }

        // 6. A server that never sends anything gives up after the stalled attempts with a TimeoutException (retried later).
        using (var mute = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            mute.Start();
            int port = ((System.Net.IPEndPoint)mute.LocalEndpoint).Port;
            var held = new List<System.Net.Sockets.TcpClient>();
            _ = Task.Run(async () => { while (true) { try { held.Add(await mute.AcceptTcpClientAsync()); } catch { return; } } });
            Exception? err = null;
            try { ResumableDownload.ToFileAsync(http, $"http://127.0.0.1:{port}/x", Path.Combine(dir, "f.exe"), "f", true, TimeSpan.FromMilliseconds(200), 3, fast).GetAwaiter().GetResult(); }
            catch (Exception ex) { err = ex; }
            Check(err is TimeoutException, "silence gives up with TimeoutException: " + err?.GetType().Name);
            foreach (var c in held) c.Dispose();
        }
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}


static void ExtractFolderFrameworkDependent()
{
    string root = Path.Combine(Path.GetTempPath(), "lzxextract-fw-" + Guid.NewGuid().ToString("N"));
    try
    {
        string extract = Path.Combine(root, ".net", "SteamLZXTray");
        foreach (var (name, age) in new[] { ("oldScA", 30), ("oldScB", 10) })
        {
            var d = Directory.CreateDirectory(Path.Combine(extract, name));
            File.WriteAllBytes(Path.Combine(d.FullName, "lib.dll"), new byte[100]);
            d.CreationTimeUtc = DateTime.UtcNow.AddMinutes(-age);
        }

        Check(LeftoverCleanup.KeepExtractDir(extract, null, null, AppFlavor.Framework) == null,
            "noframework, unidentified: do not fall back to the newest leftover folder");
        Check(LeftoverCleanup.KeepExtractDir(extract, null, null, AppFlavor.SelfContained) == Path.Combine(extract, "oldScB"),
            "self-contained still falls back to newest when the folder can't be identified");
        Check(LeftoverCleanup.KeepExtractDir(extract, "fwBundle", Path.Combine(extract, "oldScB"), AppFlavor.Framework) == null,
            "noframework keeps no unpack folder, even when a bundle ID or loaded path is present");

        LeftoverCleanup.Run(Path.Combine(root, "Programs"), Path.Combine(root, "updates"), extract, new Version(2026, 12, 3, 1),
            LeftoverCleanup.KeepExtractDir(extract, null, null, AppFlavor.Framework));
        var left = Directory.Exists(extract) ? Directory.GetDirectories(extract) : Array.Empty<string>();
        Check(left.Length == 0, "all leftover unpack folders removed: " + string.Join(", ", left.Select(Path.GetFileName)));
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}

static void FlavorSwitchRuntimeCleanup()
{
    Check(LeftoverCleanup.IsStaleInstallRuntimeFile("hostpolicy.dll")
          && LeftoverCleanup.IsStaleInstallRuntimeFile(@"C:\inst\SteamLZXTray.dll")
          && LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.runtimeconfig.json")
          && LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.runtimeconfig.dev.json")
          && LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.deps.json")
          && LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.pdb")
          && LeftoverCleanup.IsStaleInstallRuntimeFile("createdump.exe"),
        "known leftover runtime file patterns");
    Check(!LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.exe")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("settings.json")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("state.json")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("gamelog.json")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("skiplist")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("data-version.txt")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("SteamLZXTray.log")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("notes.txt")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("README.md")
          && !LeftoverCleanup.IsStaleInstallRuntimeFile("LICENSE"),
        "the installed exe, user data and unknown files are not runtime leftovers");
    Check(LeftoverCleanup.IsStaleInstallRuntimeDir("runtimes")
          && LeftoverCleanup.IsStaleInstallRuntimeDir(@"C:\inst\refs")
          && LeftoverCleanup.IsStaleInstallRuntimeDir(".net")
          && !LeftoverCleanup.IsStaleInstallRuntimeDir("logs")
          && !LeftoverCleanup.IsStaleInstallRuntimeDir("updates"),
        "only known runtime directory names in the install dir");

    string root = Path.Combine(Path.GetTempPath(), "lzxflavorclean-" + Guid.NewGuid().ToString("N"));
    try
    {
        string install = Path.Combine(root, "Programs", "SteamLZXTray");
        string data = Path.Combine(root, "SteamLZXTray");
        string updates = Path.Combine(data, "updates");
        string extract = Path.Combine(root, "Temp", ".net", "SteamLZXTray");
        void Make(string path, int bytes = 10) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, new byte[bytes]); }

        Make(Path.Combine(install, "SteamLZXTray.exe"), 100);
        Make(Path.Combine(install, "SteamLZXTray.dll"), 40);
        Make(Path.Combine(install, "hostpolicy.dll"), 40);
        Make(Path.Combine(install, "hostfxr.dll"), 40);
        Make(Path.Combine(install, "SteamLZXTray.runtimeconfig.json"), 20);
        Make(Path.Combine(install, "SteamLZXTray.deps.json"), 20);
        Make(Path.Combine(install, "SteamLZXTray.pdb"), 20);
        Make(Path.Combine(install, "createdump.exe"), 20);
        Make(Path.Combine(install, "runtimes", "win-x64", "native", "sni.dll"), 30);
        Make(Path.Combine(install, "notes.txt"), 8);
        Make(Path.Combine(install, "settings.json"), 8); // if a file landed here it is not a known runtime pattern
        foreach (var keep in new[] { "settings.json", "state.json", "gamelog.json", "skiplist", "data-version.txt", Path.Combine("logs", "SteamLZXTray.log") })
            Make(Path.Combine(data, keep));
        Make(Path.Combine(extract, "oldScA", "lib.dll"), 100);
        Make(Path.Combine(extract, "oldScB", "lib.dll"), 100);

        // Self-contained -> noframework (or already running as noframework): no unpack folder is kept.
        var toNf = LeftoverCleanup.Run(install, updates, extract, new Version(2026, 12, 3, 6),
            LeftoverCleanup.KeepExtractDir(extract, "oldScB", Path.Combine(extract, "oldScA"), AppFlavor.Framework));
        string[] gone = {
            Path.Combine(install, "SteamLZXTray.dll"), Path.Combine(install, "hostpolicy.dll"), Path.Combine(install, "hostfxr.dll"),
            Path.Combine(install, "SteamLZXTray.runtimeconfig.json"), Path.Combine(install, "SteamLZXTray.deps.json"),
            Path.Combine(install, "SteamLZXTray.pdb"), Path.Combine(install, "createdump.exe"), Path.Combine(install, "runtimes"),
            Path.Combine(extract, "oldScA"), Path.Combine(extract, "oldScB"),
        };
        foreach (var g in gone) Check(!File.Exists(g) && !Directory.Exists(g), "noframework should remove: " + g);
        string[] kept = {
            Path.Combine(install, "SteamLZXTray.exe"), Path.Combine(install, "notes.txt"), Path.Combine(install, "settings.json"),
            Path.Combine(data, "settings.json"), Path.Combine(data, "state.json"), Path.Combine(data, "gamelog.json"),
            Path.Combine(data, "skiplist"), Path.Combine(data, "data-version.txt"), Path.Combine(data, "logs", "SteamLZXTray.log"),
        };
        foreach (var k in kept) Check(File.Exists(k), "noframework must keep: " + k);
        Check(toNf.InUse == 0 && toNf.Removed.Count == gone.Length, $"noframework cleanup result: {toNf.Removed.Count} removed, {toNf.InUse} in use");

        // Noframework -> self-contained: leftover runtime files next to the exe still go; the running unpack folder stays.
        Make(Path.Combine(install, "SteamLZXTray.dll"), 40);
        Make(Path.Combine(install, "SteamLZXTray.runtimeconfig.json"), 20);
        Make(Path.Combine(install, "SteamLZXTray.deps.json"), 20);
        Make(Path.Combine(extract, "oldNf", "lib.dll"), 80);
        Make(Path.Combine(extract, "currentSc", "lib.dll"), 80);
        var toSc = LeftoverCleanup.Run(install, updates, extract, new Version(2026, 12, 3, 6),
            LeftoverCleanup.KeepExtractDir(extract, "currentSc", null, AppFlavor.SelfContained));
        foreach (var g in new[] {
            Path.Combine(install, "SteamLZXTray.dll"), Path.Combine(install, "SteamLZXTray.runtimeconfig.json"),
            Path.Combine(install, "SteamLZXTray.deps.json"), Path.Combine(extract, "oldNf") })
            Check(!File.Exists(g) && !Directory.Exists(g), "self-contained should remove stale: " + g);
        Check(File.Exists(Path.Combine(install, "SteamLZXTray.exe")) && File.Exists(Path.Combine(extract, "currentSc", "lib.dll")),
            "self-contained keeps the exe and its own unpack folder");
        Check(File.Exists(Path.Combine(data, "settings.json")) && File.Exists(Path.Combine(data, "state.json")),
            "user data stays untouched after a switch to self-contained");
        Check(toSc.InUse == 0, "no files in use");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}



static void OtherIoDetectionIgnoresOwnAndSeesOtherApps()
{
    // Other-app I/O is min(volume leftover after our process, other processes' Read+Write).
    // System (WOF compact) is not in the other-process sum, so it is not treated as another app.
    // The exe name is unused: the same for every published asset, both flavors, and a renamed exe.
    const double mb = 1048576.0;
    const double threshold = 50 * mb; // default DriveThresholdMBps
    static double Ema(double prev, double now, bool have) => VolumeOtherIo.SmoothDisk(prev, now, have);

    string[] names =
    {
        AssetNames.InstallerExe,
        AssetNames.WithFrameworkExe,
        AssetNames.FrameworkExe,
        "SteamLZXTray-framework.exe",
        "SteamLZXTray-selfcontained.exe",
        "renamed-copy.exe",
        "dotnet.exe",
    };
    foreach (var want in Flavors.ReleaseExeNames(AppFlavor.SelfContained).Concat(Flavors.ReleaseExeNames(AppFlavor.Framework)))
        Check(names.Contains(want), "published flavor exe is in the self-I/O name list: " + want);

    foreach (var name in names)
    {
        // (a) WOF/System leftover during and after files, no other apps: must not pause.
        double smoothed = 0;
        bool have = false;
        for (int file = 0; file < 5; file++)
        {
            for (int i = 0; i < 3; i++)
            {
                double otherNow = VolumeOtherIo.OtherBytesPerSec(220 * mb, 5 * mb, 0);
                Check(otherNow == 0, name + ": WOF/System leftover is not other-app I/O during compact");
                smoothed = Ema(smoothed, otherNow, have);
                have = true;
            }
            for (int i = 0; i < 2; i++)
            {
                double otherNow = VolumeOtherIo.OtherBytesPerSec(200 * mb, 0, 0);
                Check(otherNow == 0, name + ": residual WOF/System I/O after a file is not other-app I/O");
                smoothed = Ema(smoothed, otherNow, have);
            }
            Check(smoothed < threshold, name + ": EMA stays below the drive threshold when only our compact I/O is on the volume");
        }

        // (b) Other-app I/O arriving right after a file (the .02 credit path hid this).
        {
            double otherNow = VolumeOtherIo.OtherBytesPerSec(250 * mb, 0, 80 * mb);
            Check(otherNow == 80 * mb, name + ": a game download or copy on this volume is detected even right after our file");
            for (int i = 0; i < 5; i++)
            {
                otherNow = VolumeOtherIo.OtherBytesPerSec(250 * mb, 0, 80 * mb);
                smoothed = Ema(smoothed, otherNow, have);
                have = true;
            }
            Check(smoothed > threshold, name + ": sustained other-app I/O on the volume exceeds the drive threshold");
        }
    }

    // Other-app I/O during our compact: leftover includes WOF, but the cap is the other-process rate.
    {
        double otherNow = VolumeOtherIo.OtherBytesPerSec(300 * mb, 5 * mb, 80 * mb);
        Check(otherNow == 80 * mb, "other-app I/O is detected during our compact (capped at the other-process rate, not the WOF leftover)");
        Check(otherNow > threshold, "that other-app I/O is above the drive threshold");
    }

    // Other-app I/O on a different volume does not pause work on a quiet library drive.
    {
        double otherNow = VolumeOtherIo.OtherBytesPerSec(10 * mb, 5 * mb, 80 * mb);
        Check(otherNow == 5 * mb, "other-app I/O on a different volume is capped by this volume's leftover");
        Check(otherNow < threshold, "a quiet library volume does not pause for I/O on another drive");
    }

    Check(VolumeOtherIo.OtherBytesPerSec(40 * mb, 40 * mb, 40 * mb) == 0,
        "other I/O is zero when the volume matches our process counters");

    // Sequence matching the .01 Destiny 2 log (Drive busy 200-310 MB/s after files), then a Steam update.
    {
        double smoothed = 0;
        bool have = false;
        double[] leftovers = { 214.4, 239.8, 219.5, 217.6, 242.9, 210.3, 233.7, 245.7, 234.8, 248.3, 310.5, 211.3 };
        foreach (var v in leftovers)
        {
            double otherNow = VolumeOtherIo.OtherBytesPerSec((v + 5) * mb, 5 * mb, 0);
            Check(otherNow == 0, $"log-like {v.ToString("0.0")} MB/s WOF leftover must not count as other-app I/O");
            smoothed = Ema(smoothed, otherNow, have);
            have = true;
            Check(smoothed < threshold, "simulated Destiny 2 sequence must not trip Drive busy");
        }
        for (int i = 0; i < 6; i++)
        {
            double otherNow = VolumeOtherIo.OtherBytesPerSec(250 * mb, 0, 80 * mb);
            Check(otherNow == 80 * mb, "Steam update / copy on the volume is visible");
            smoothed = Ema(smoothed, otherNow, have);
        }
        Check(smoothed > threshold, "simulated Steam update after the Destiny 2 sequence must trip Drive busy");
    }

    Check(VolumeOtherIo.IsExcludedPid(4, 99), "System is excluded");
    Check(VolumeOtherIo.IsExcludedPid(0, 99), "Idle is excluded");
    Check(VolumeOtherIo.IsExcludedPid(123, 123), "our PID is excluded");
    Check(!VolumeOtherIo.IsExcludedPid(456, 123), "other PIDs are counted");
    Check(VolumeOtherIo.DiskTransferCount(1, 2) == 3, "process rates use Read+Write only");
}


static void StatusPageDriveRatesStayConsistent()
{
    // Drive (total) used to be the raw last-second PDH value; Drive (other apps) was an EMA
    // of the capped other-app rate. After a busy stretch, a sudden drop made lagged other
    // read higher than the new raw total; a spike did the reverse. Both now use the same window.
    const double mb = 1048576.0;

    double laggedOther = 0;
    bool have = false;
    for (int i = 0; i < 6; i++)
    {
        double volume = 200 * mb;
        laggedOther = VolumeOtherIo.SmoothDisk(laggedOther, VolumeOtherIo.OtherBytesPerSec(volume, 0, 200 * mb), have);
        have = true;
    }
    double rawTotalAfterDrop = 10 * mb;
    laggedOther = VolumeOtherIo.SmoothDisk(laggedOther, VolumeOtherIo.OtherBytesPerSec(rawTotalAfterDrop, 0, 10 * mb), true);
    Check(laggedOther > rawTotalAfterDrop,
        "reproduces the flip: a decaying other-apps EMA exceeds the raw last-second total after a drop");

    double other = 0, total = 0;
    have = false;
    (double Volume, double Own, double Others)[] samples =
    {
        (200 * mb, 0, 200 * mb),
        (200 * mb, 0, 200 * mb),
        (200 * mb, 0, 200 * mb),
        (200 * mb, 0, 200 * mb),
        (200 * mb, 0, 200 * mb),
        (10 * mb, 0, 10 * mb),    // drop: previously other > total
        (10 * mb, 0, 10 * mb),
        (180 * mb, 0, 180 * mb),  // spike: previously total >> other
        (20 * mb, 0, 20 * mb),
        (250 * mb, 5 * mb, 80 * mb), // compact plus other apps
        (220 * mb, 5 * mb, 0),       // compact only: other 0, total high
        (0, 0, 80 * mb),             // other-process I/O on another volume
    };
    foreach (var sample in samples)
    {
        double otherNow = VolumeOtherIo.OtherBytesPerSec(sample.Volume, sample.Own, sample.Others);
        Check(otherNow <= sample.Volume, "capped other-now never exceeds the volume total");
        (other, total) = VolumeOtherIo.SmoothDiskPair(other, total, have, otherNow, sample.Volume);
        have = true;
        Check(other <= total, $"status other ({other / mb:0.0} MB/s) must not exceed total ({total / mb:0.0} MB/s)");
        Check(other >= 0 && total >= 0, "rates are not negative");
    }

    (other, total) = VolumeOtherIo.SmoothDiskPair(200 * mb, 200 * mb, true, 10 * mb, 10 * mb);
    Check(other <= total, "after a drop, lagged other is not shown higher than the lagged total");
    Check(other == total, "when other-now equals the volume total, the smoothed pair stays equal");

    (other, total) = VolumeOtherIo.SmoothDiskPair(0, 0, false, 0, 220 * mb);
    Check(other == 0, "compact-only I/O is not shown as other apps");
    Check(total == 220 * mb, "drive total still shows the volume's compact I/O");

    // Defensive cap: even if a stale other-now somehow exceeds this sample's total, the pair stays consistent.
    (other, total) = VolumeOtherIo.SmoothDiskPair(200 * mb, 50 * mb, true, 200 * mb, 10 * mb);
    Check(other <= total, "SmoothDiskPair caps a stale other-apps value by the smoothed total");
}

static void SparseAllocatedRanges()
{
    const uint archive = 0x20;
    // Voyagers of Nera: pakchunk0-Windows.pak (27.84 GiB) and the listen-server exe (171.8 MiB).
    const long pak = 27_84L * 1024 * 1024 * 1024 / 100; // 27.84 GiB
    const long exe = 171_8L * 1024 * 1024 / 10;         // 171.8 MiB
    const long min = 4096;

    // One range covering the file: the sparse flag is cleared and the file is compressed.
    foreach (var logical in new[] { pak, exe })
    {
        var full = new[] { new FileWalk.ByteRange(0, logical) };
        Check(FileWalk.CoversExactly(logical, full), $"one full range covers {logical}");
        var kind = FileWalk.Classify(archive | FileWalk.Sparse, logical, min, false, 0, false, false);
        int calls = 0;
        bool restored = false;
        int err = FileWalk.Apply(true, true, clearFirst =>
        {
            calls++;
            return clearFirst ? 0 : 50; // WOF refuses the sparse source, then accepts it
        }, () => restored = true);
        Check(kind == FileWalkKind.Compress && err == 0 && calls == 2 && !restored,
            $"full range is cleared and compressed (logical {logical}, calls {calls}, err {err})");
        Check(!FileWalk.ShouldSkipSparse(true, true), "a full cover is not a skip");
    }

    // Two adjacent ranges are the same as one full range.
    Check(FileWalk.CoversExactly(pak, new[] { new FileWalk.ByteRange(0, pak / 2), new FileWalk.ByteRange(pak / 2, pak - pak / 2) }),
        "adjacent ranges that meet exactly are a full cover");
    // A cluster-rounded tail still covers the logical end. A shortfall does not.
    Check(FileWalk.CoversExactly(exe, new[] { new FileWalk.ByteRange(0, exe + 4096) }), "a range past EOF still covers the file");

    // WOF accepts the sparse file on the first try: still compressed, flag left alone.
    int plainCalls = 0;
    bool plainRestored = false;
    int plain = FileWalk.Apply(true, true, _ => { plainCalls++; return 0; }, () => plainRestored = true);
    Check(plain == 0 && plainCalls == 1 && !plainRestored, "a sparse file WOF accepts is compressed without clearing the flag");

    // A hole of 4 KiB is not cleared and is skipped. The old GetCompressedFileSize check allowed that shortfall.
    foreach (var (logical, ranges, why) in new (long, FileWalk.ByteRange[], string)[]
    {
        (pak, new[] { new FileWalk.ByteRange(0, pak - 4096) }, "4 KiB hole at the end"),
        (8192, new[] { new FileWalk.ByteRange(0, 4096) }, "4 KiB file that is only half allocated"),
        (pak, new[] { new FileWalk.ByteRange(0, 4096), new FileWalk.ByteRange(8192, pak - 8192) }, "4 KiB hole in the middle"),
        (pak, Array.Empty<FileWalk.ByteRange>(), "no allocated ranges"),
    })
    {
        Check(!FileWalk.CoversExactly(logical, ranges), why + " is not a full cover");
        Check(FileWalk.ShouldSkipSparse(true, false), why + " is skipped");
        Check(!FileWalk.ShouldClearSparseAndRetry(50, true, false), why + " is not cleared");
        int calls = 0;
        // The walk does not call Apply when the query says there is a hole. Guard that a call with
        // coversExactly false also refuses to clear.
        int err = FileWalk.Apply(true, false, clearFirst => { calls++; return clearFirst ? 0 : 50; });
        Check(err == 50 && calls == 1, why + " does not clear or retry");
    }

    // A failed query (null) means no clear and a skip.
    Check(!FileWalk.CoversExactly(pak, null), "a failed query is not a cover");
    Check(FileWalk.ShouldSkipSparse(true, null), "a failed query skips the sparse file");
    Check(!FileWalk.ShouldClearSparseAndRetry(50, true, false), "a failed query does not clear");
    int failedCalls = 0;
    int failed = FileWalk.Apply(true, false, clearFirst => { failedCalls++; return clearFirst ? 0 : 87; });
    Check(failed == 87 && failedCalls == 1, "a failed query does not retry after WOF refuses");

    // SET failed after the clear: the flag is restored. A kept compression is not.
    bool rolledBack = false;
    int rolled = FileWalk.Apply(true, true, clearFirst => clearFirst ? 87 : 50, () => rolledBack = true);
    Check(rolled == 87 && rolledBack, "a failed compress after the clear restores the sparse flag");
    Check(FileWalk.ShouldRestoreSparse(clearedSparse: true, compressionKept: false), "undoing compression restores the flag");
    Check(!FileWalk.ShouldRestoreSparse(clearedSparse: true, compressionKept: true), "a kept compression leaves the flag cleared");
    Check(!FileWalk.ShouldRestoreSparse(clearedSparse: false, compressionKept: false), "a file that was not cleared is not restored");

    bool undone = false;
    int kept = FileWalk.Apply(true, true, clearFirst => clearFirst ? 0 : 50, () => undone = true);
    Check(kept == 0 && !undone && FileWalk.ShouldRestoreSparse(true, false),
        "clear-then-success does not restore yet; a later undo does");

    // Already WOF: the file is sparse, but it is not a hole to skip.
    var backed = FileWalk.Classify(FileWalk.Sparse, pak, min, false, 0, false, true);
    Check(backed == FileWalkKind.AlreadyCompressed, "WOF-backed sparse file is already compressed");

    foreach (var (bit, why) in new (uint, string)[]
    {
        (FileWalk.Encrypted, "encrypted"),
        (FileWalk.Offline, "offline"),
        (FileWalk.RecallOnOpen, "cloud placeholder (recall on open)"),
        (FileWalk.RecallOnDataAccess, "cloud placeholder (recall on data access)"),
        (FileWalk.NtfsCompressed, "NTFS-compressed"),
    })
    {
        var kind = FileWalk.Classify(bit, pak, min, false, 0, false, false);
        Check(kind == FileWalkKind.Skip, why + " stays skipped");
    }

    Check(FileWalk.Classify(archive, pak, min, false, 0, false, false) == FileWalkKind.Compress, "an ordinary file is unchanged");
    Check(FileWalk.Classify(archive | FileWalk.Sparse, pak, min, false, 0, false, false) == FileWalkKind.Compress,
        "a sparse file is attempted; holes are decided from the allocated ranges, not the attribute");
    Check(!FileWalk.ShouldClearSparseAndRetry(FileWalk.ErrorNotBeneficial, true, true), "not-beneficial is not a sparse refusal");
    Check(!FileWalk.ShouldClearSparseAndRetry(FileWalk.ErrorDiskFull, true, true), "disk full is not a sparse refusal");
    Check(!FileWalk.ShouldClearSparseAndRetry(FileWalk.ErrorSharingViolation, true, true), "in use is not a sparse refusal");
}

static void StaleManifestCountsAndLiveUpdateWaits()
{
    const string staleKey = @"D:\SteamLibrary|2183920";
    const string haloKey = @"D:\SteamLibrary|976730";
    AcfInfo? Read(string body)
    {
        string path = TempFile(body);
        try { return AcfInfo.Read(path); }
        finally { try { File.Delete(path); } catch { } }
    }

    // Idle install. StateFlags is 4. StagingSize, TargetBuildID and the Bytes* counters are stale leftovers.
    var stale = Read("""
        "AppState"
        {
            "appid" "2183920"
            "name" "Voyagers of Nera"
            "StateFlags" "4"
            "installdir" "Voyagers of Nera"
            "buildid" "100"
            "TargetBuildID" "200"
            "StagingSize" "29890000000"
            "BytesToDownload" "1000"
            "BytesDownloaded" "0"
            "BytesToStage" "1000"
            "BytesStaged" "0"
            "LastUpdated" "1"
            "SizeOnDisk" "2"
        }
        """);
    if (stale == null) throw new Exception("stale manifest did not parse");
    Check(stale.StateFlags == 4 && stale.BuildId == "100", "stale manifest keeps the installed flags and build");
    Check(SteamGameState.IsFullyInstalled(stale) && SteamGameState.IsCounted(stale), "flags 4 is installed; stale fields are ignored");
    Check(!SteamGameState.IsUpdating(stale.StateFlags), "flags 4 is not an update");
    var staleState = SteamGameState.FromAcf(stale);
    Check(SteamUpdateQueue.ShouldQueue(stale.StateFlags, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "watcher queues a flags-4 game even when the ACF still has stale staging fields");
    Check(SteamUpdateQueue.ShouldStartTriggered(staleKey, staleState), "a triggered walk does not wait on stale StagingSize or TargetBuildID");
    SameSet(PropertyNames(staleState), new[] { "Name", "BuildId", "LastUpdated", "SizeOnDisk", "StateFlags" },
        "staging fields are not stored in state.json");

    var (staleWalks, staleCounts) = CountDiscovered(stale);
    Check(staleWalks.Count == 1 && staleWalks[0].Apps.Count == 1 && staleWalks[0].Apps[0].AppId == "2183920",
        "flags 4 with stale StagingSize, TargetBuildID and Bytes* is discovered");
    Check(staleCounts.Total == 1 && staleCounts.Done == 1, "that game is counted in the total");

    // Halo: 1042 = UpdateRequired | Locked | UpdateStarted. No FullyInstalled bit. Still on disk.
    const int haloFlags = 1042;
    Check(haloFlags == (SteamGameState.UpdateRequired | SteamGameState.Locked | SteamGameState.UpdateStarted),
        "1042 is UpdateRequired | Locked | UpdateStarted");
    Check(SteamGameState.IsUpdating(haloFlags), "1042 is a live update");
    Check(!SteamGameState.IsFullyInstalled(haloFlags), "1042 is not ready to compress");
    Check(SteamGameState.IsCounted(haloFlags), "1042 is still counted");
    var halo = Acf("976730", "Halo Infinite", "Halo Infinite", haloFlags, "50");
    Check(SteamGameState.IsCounted(halo) && !SteamGameState.IsFullyInstalled(halo), "Halo's manifest is counted and not ready");
    var haloState = SteamGameState.FromAcf(halo);
    Check(!SteamUpdateQueue.ShouldQueue(haloFlags, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "a scan does not queue Halo while the update bits are set");
    Check(!SteamUpdateQueue.ShouldStartTriggered(haloKey, haloState), "a triggered walk waits while StateFlags is 1042");
    var (haloWalks, haloCounts) = CountDiscovered(halo);
    Check(haloWalks.Count == 1 && haloWalks[0].Apps[0].AppId == "976730", "StateFlags 1042 is discovered");
    Check(haloCounts.Total == 1, "StateFlags 1042 is counted");

    // A game that is actually gone is not counted. An update that is only "available" is not updating.
    Check(!SteamGameState.IsCounted(SteamGameState.Uninstalled), "uninstalled is not counted");
    Check(!SteamGameState.IsCounted(SteamGameState.FullyInstalled | SteamGameState.FilesMissing), "files missing is not counted");
    Check(SteamGameState.IsUpdatePending(SteamGameState.FullyInstalled | SteamGameState.UpdateRequired),
        "UpdateRequired means Steam has the game queued");
    Check(SteamGameState.IsUpdating(SteamGameState.FullyInstalled | SteamGameState.UpdatePaused), "a paused update waits");

    // Per-app state is kept while the ACF is still in the library. .08 dropping the app from discovery
    // did not, by itself, delete savings or the exclusion: both prune only when the key is not kept.
    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { staleKey, haloKey };
    var catalogued = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\SteamLibrary" };
    var pruned = AppSettings.KeysToPrune(new[] { staleKey, haloKey }, keep, catalogued, steamFound: true);
    Check(pruned.Count == 0, "an app that disappeared from an older discovery pass is not pruned while its ACF is kept");

    // Steam replaced the pak. The old skip-list identity still skips; a new fully allocated sparse file is attempted.
    const long pak = 27_84L * 1024 * 1024 * 1024 / 100;
    const long exe = 171_8L * 1024 * 1024 / 10;
    const long oldPak = pak - 50_000_000L;
    Check(FileWalk.Classify(0x20 | FileWalk.Sparse, oldPak, 4096, false, 0, skipListed: true, false) == FileWalkKind.Skip,
        "the previous file identity can still be skip-listed");
    foreach (var size in new[] { pak, exe })
    {
        var kind = FileWalk.Classify(0x20 | FileWalk.Sparse, size, 4096, false, 0, skipListed: false, false);
        Check(FileWalk.CoversExactly(size, new[] { new FileWalk.ByteRange(0, size) }), "the replaced file has no hole");
        int err = FileWalk.Apply(true, true, clearFirst => clearFirst ? 0 : 87);
        Check(kind == FileWalkKind.Compress && err == 0, "the replaced file is attempted and compressed");
    }
}

// Dec 9, 2026 manifests. Bytes*, StagingSize and TargetBuildID are present so a regression that
// starts reading them fails these checks. They are not signals.

static AcfInfo ReadAcf(string body)
{
    string path = TempFile(body);
    try
    {
        var acf = AcfInfo.Read(path);
        if (acf == null) throw new Exception("manifest did not parse");
        return acf;
    }
    finally { try { File.Delete(path); } catch { } }
}

static SteamGameState Fingerprint(string name, string build, string updated, string size, int flags) =>
    new() { Name = name, BuildId = build, LastUpdated = updated, SizeOnDisk = size, StateFlags = flags };

static void QueuedUpdateFlags6DoesNotQueue()
{
    // Team Fortress 2, queued, not started. StateFlags 6. 408752111 bytes still to download, none downloaded.
    var tf2 = ReadAcf("""
        "AppState"
        {
            "appid" "440"
            "name" "Team Fortress 2"
            "StateFlags" "6"
            "installdir" "Team Fortress 2"
            "LastUpdated" "1795708261"
            "SizeOnDisk" "32362296548"
            "StagingSize" "0"
            "buildid" "26937511"
            "BytesToDownload" "408752111"
            "BytesDownloaded" "0"
            "BytesToStage" "0"
            "BytesStaged" "0"
            "TargetBuildID" "27245850"
        }
        """);
    const string key = @"c:\program files (x86)\steam|440";
    Check(tf2.StateFlags == 6 && tf2.BuildId == "26937511", "flags 6 and the installed build are what the manifest says");
    Check(SteamGameState.IsUpdatePending(tf2.StateFlags) && !SteamGameState.IsReadyToCompress(tf2), "queued update is pending, not ready");
    Check(SteamGameState.IsFullyInstalled(tf2) && SteamGameState.IsCounted(tf2), "flags 6 stays installed for the total and the Exclusion list");
    var state = SteamGameState.FromAcf(tf2);
    Check(!SteamUpdateQueue.ShouldQueue(tf2.StateFlags, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "a scan does not queue flags 6");
    Check(!SteamUpdateQueue.ShouldStartTriggered(key, state), "a triggered walk waits at flags 6");
    var (walks, counts) = CountDiscovered(tf2);
    Check(walks.Count == 1 && walks[0].Apps[0].AppId == "440" && counts.Total == 1, "flags 6 is still discovered and counted");
}

static void InProgressFlags1030IsPending()
{
    // Stellaris, update running. 1030 = UpdateRequired | FullyInstalled | UpdateStarted.
    var stellaris = ReadAcf("""
        "AppState"
        {
            "appid" "281990"
            "name" "Stellaris"
            "StateFlags" "1030"
            "installdir" "Stellaris"
            "LastUpdated" "1796341031"
            "SizeOnDisk" "31602211251"
            "StagingSize" "318515847"
            "buildid" "26940520"
            "BytesToDownload" "206890416"
            "BytesDownloaded" "203515104"
            "BytesToStage" "318515847"
            "BytesStaged" "311943983"
            "TargetBuildID" "27144646"
        }
        """);
    Check(stellaris.StateFlags == 1030 && stellaris.BuildId == "26940520", "flags 1030 keeps the build that is still on disk");
    Check(1030 == (SteamGameState.UpdateRequired | SteamGameState.FullyInstalled | SteamGameState.UpdateStarted), "1030 is those three bits");
    Check(SteamGameState.IsUpdatePending(1030) && SteamGameState.IsUpdating(1030), "an in-progress update is pending");
    Check(!SteamGameState.IsReadyToCompress(stellaris) && !SteamGameState.IsFullyInstalled(stellaris), "flags 1030 is not ready");
    Check(SteamGameState.IsCounted(stellaris), "the files are still on disk, so it stays in the total");
    const string key = @"c:\program files (x86)\steam|281990";
    Check(!SteamUpdateQueue.ShouldQueue(1030, knownSame: false, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false),
        "a scan does not queue flags 1030");
    Check(!SteamUpdateQueue.ShouldStartTriggered(key, SteamGameState.FromAcf(stellaris)), "a triggered walk waits at flags 1030");
}

static void StaleIdleFlags4IsReady()
{
    // X3: Reunion is idle at flags 4 with a leftover StagingSize of the whole install.
    var x3 = ReadAcf("""
        "AppState"
        {
            "appid" "2810"
            "name" "X3: Reunion"
            "StateFlags" "4"
            "installdir" "X3 - Reunion"
            "LastUpdated" "1757177507"
            "SizeOnDisk" "4430232700"
            "StagingSize" "4428038045"
            "buildid" "12521808"
            "BytesToDownload" "0"
            "BytesDownloaded" "0"
            "BytesToStage" "0"
            "BytesStaged" "0"
            "TargetBuildID" "12521808"
        }
        """);
    // Train Simulator Classic is idle at flags 4. TargetBuildID is an old build, not the installed one.
    var train = ReadAcf("""
        "AppState"
        {
            "appid" "24010"
            "name" "Train Simulator Classic"
            "StateFlags" "4"
            "installdir" "RailWorks"
            "LastUpdated" "1761405278"
            "SizeOnDisk" "8450010834"
            "StagingSize" "0"
            "buildid" "20528197"
            "BytesToDownload" "0"
            "BytesDownloaded" "0"
            "TargetBuildID" "26080186"
        }
        """);
    // Garry's Mod is idle at flags 4. The Bytes* counters are leftovers from a finished download.
    var gmod = ReadAcf("""
        "AppState"
        {
            "appid" "4000"
            "name" "Garry's Mod"
            "StateFlags" "4"
            "installdir" "GarrysMod"
            "LastUpdated" "1796340643"
            "SizeOnDisk" "7326566277"
            "StagingSize" "0"
            "buildid" "27128702"
            "BytesToDownload" "976432"
            "BytesDownloaded" "976432"
            "BytesToStage" "174195209"
            "BytesStaged" "174195209"
            "TargetBuildID" "27128702"
        }
        """);
    foreach (var acf in new[] { x3, train, gmod })
    {
        Check(acf.StateFlags == 4, acf.Name + " stays flags 4");
        Check(!SteamGameState.IsUpdatePending(acf.StateFlags) && SteamGameState.IsReadyToCompress(acf),
            acf.Name + " is ready; stale StagingSize, TargetBuildID and Bytes* are not an update");
        Check(SteamUpdateQueue.ShouldStartTriggered(@"c:\program files (x86)\steam|" + acf.AppId, SteamGameState.FromAcf(acf)),
            acf.Name + " does not wait on stale fields");
    }
}

static void UpdateRequiredTransitionQueuesOnlyNewBuild()
{
    const string tf2 = @"c:\program files (x86)\steam|440";
    var idle = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 4);
    var queued = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 6);
    var finished = Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 4);
    var lastKnown = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase) { [tf2] = idle };
    var current = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase) { [tf2] = queued };

    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>()).Count == 0,
        "4 to 6 does not queue");

    lastKnown[tf2] = queued;
    current[tf2] = finished;
    var changed = SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>());
    Check(changed.Count == 1 && changed[0].Key == tf2 && changed[0].State.BuildId == "27245850",
        "6 to 4 with a new buildid queues");
    Check(SteamUpdateQueue.DecideTriggered(tf2, finished, queued) == SteamUpdateQueue.TriggerDecision.Start,
        "the queued key starts once the new build is in place");
    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, new[] { tf2 }).Count == 0,
        "a key that is already pending is not queued a second time");

    current[tf2] = idle;
    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>()).Count == 0,
        "6 to 4 with the same buildid does not queue");
    Check(SteamUpdateQueue.DecideTriggered(tf2, idle, queued) == SteamUpdateQueue.TriggerDecision.Drop,
        "6 to 4 with the same buildid causes no walk");
}

static void ScheduledPassSkipsQueuedUpdate()
{
    var queued = new[] { Acf("440", "Team Fortress 2", "Team Fortress 2", 6, "26937511") };
    var running = new[] { Acf("281990", "Stellaris", "Stellaris", 1030, "26940520") };
    var idle = new[] { Acf("2810", "X3: Reunion", "X3 - Reunion", 4, "12521808") };
    Check(!SteamUpdateQueue.IncludeInPass(queued), "a scheduled or full pass skips flags 6");
    Check(!SteamUpdateQueue.IncludeInPass(running), "a scheduled or full pass skips flags 1030");
    Check(SteamUpdateQueue.IncludeInPass(idle), "flags 4 is in the pass");
    Check(SteamUpdateQueue.IncludeInPass(Array.Empty<AcfInfo>()), "a custom folder has no manifest and stays in the pass");
}

static void FlipToQueuedBeforeWalkIsRequeued()
{
    // The batch was built while Team Fortress 2 was flags 4. The ACF read just before its turn is flags 6.
    const string tf2 = @"c:\program files (x86)\steam|440";
    var gate = SteamUpdateQueue.GateWalk(new[] { 6 });
    Check(!gate.Walk && gate.Requeue, "flags 6 is skipped and the key stays queued");
    var pending = new List<string>();
    Check(SteamUpdateQueue.LeaveQueued(pending, tf2), "the key is added");
    Check(pending.Count == 1 && pending[0] == tf2, "one queue entry");
    Check(!SteamUpdateQueue.LeaveQueued(pending, tf2), "a second defer does not add another entry");
    var running = SteamUpdateQueue.GateWalk(new[] { 1030 });
    Check(!running.Walk && running.Requeue, "flags 1030 between the batch and the walk is skipped and requeued");
    var settled = SteamUpdateQueue.GateWalk(new[] { 4 });
    Check(settled.Walk && !settled.Requeue, "flags 4 still walks");
    Check(SteamUpdateQueue.GateWalk(Array.Empty<int>()).Walk, "a custom folder, or an unreadable manifest, is not deferred");
}

static void PendingStateIsNotLastKnown()
{
    const string tf2 = @"c:\program files (x86)\steam|440";
    const string x3 = @"c:\program files (x86)\steam|2810";
    var idle = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 4);
    var queued = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 6);
    var x3state = Fingerprint("X3: Reunion", "12521808", "1757177507", "4430232700", 4);
    var cache = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase) { [tf2] = idle };

    Check(!SteamUpdateQueue.RecordProcessed(cache, tf2, queued), "RecordProcessed refuses a pending state");
    Check(cache[tf2].StateFlags == 4 && cache[tf2].BuildId == "26937511", "the settled baseline is left in place");

    var seeded = SteamUpdateQueue.BaselineWithoutPending(new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [tf2] = queued,
        [x3] = x3state,
    });
    Check(!seeded.ContainsKey(tf2) && seeded.ContainsKey(x3) && seeded[x3].StateFlags == 4,
        "the first-run baseline omits a game Steam has queued");
    Check(SteamUpdateQueue.RecordProcessed(cache, x3, x3state) && cache[x3].StateFlags == 4 && cache[x3].BuildId == "12521808",
        "a settled game is recorded");
}

static void UpgradePendingTriggersWaitForNewBuild()
{
    const string lib = @"c:\program files (x86)\steam";
    string Key(string id) => lib + "|" + id;
    var tf2 = Key("440");
    var dreamlight = Key("1401590");
    var stellaris = Key("281990");
    var anno = Key("48240");

    // LastKnown as v2026.12.04.10 left it. Dreamlight was marked complete while its flags were 6.
    // The other three still have the flags-4 baseline from before the queue.
    var lastKnown = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [tf2] = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 4),
        [dreamlight] = Fingerprint("Disney Dreamlight Valley", "26741906", "1795033892", "29353919012", 6),
        [stellaris] = Fingerprint("Stellaris", "26940520", "1796341031", "31602211251", 4),
        [anno] = Fingerprint("Anno 2070", "11514956", "1756479692", "4276585126", 4),
    };
    var current = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [tf2] = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 6),
        [dreamlight] = Fingerprint("Disney Dreamlight Valley", "26741906", "1795033892", "29353919012", 6),
        [stellaris] = Fingerprint("Stellaris", "26940520", "1796341031", "31602211251", 1030),
        [anno] = Fingerprint("Anno 2070", "11514956", "1756479692", "4276585126", 6),
    };
    var pending = new List<string> { tf2, dreamlight, stellaris, anno };

    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, Array.Empty<string>()).Count == 0,
        "a startup scan does not queue flags 6 or 1030, including over a flags-6 baseline");

    var waiting = SteamUpdateQueue.PartitionTriggered(pending, current, lastKnown, _ => false);
    Check(waiting.Ready.Count == 0 && waiting.Drop.Count == 0 && waiting.Hold.Count == 4
        && new HashSet<string>(waiting.Kept, StringComparer.OrdinalIgnoreCase).SetEquals(pending),
        "the existing pending keys wait; none are dropped and none walk yet");

    // Steam finishes. Three builds move to the build that was targeted. Anno's target was already its installed build.
    current[tf2] = Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 4);
    current[dreamlight] = Fingerprint("Disney Dreamlight Valley", "26987840", "1795033892", "29353919012", 4);
    current[stellaris] = Fingerprint("Stellaris", "27144646", "1796341031", "31602211251", 4);
    current[anno] = Fingerprint("Anno 2070", "11514956", "1756479692", "4276585126", 4);

    var part = SteamUpdateQueue.PartitionTriggered(pending, current, lastKnown, _ => false);
    Check(part.Ready.Count == 3 && part.Ready.Contains(tf2) && part.Ready.Contains(dreamlight) && part.Ready.Contains(stellaris),
        "each pending key walks once when flags return to 4 with a new buildid");
    Check(part.Drop.Count == 1 && part.Drop[0] == anno && part.Hold.Count == 0,
        "Anno settles to the same buildid and is not walked");
    Check(part.Kept.Count == 3 && !part.Kept.Contains(anno),
        "started keys stay queued until the walk finishes; Anno leaves now");
    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, pending).Count == 0,
        "the scan does not add a second key for a game that is already pending");

    foreach (var key in part.Ready)
        Check(SteamUpdateQueue.RecordProcessed(lastKnown, key, current[key]), key + " records the settled manifest");
    Check(lastKnown[dreamlight].StateFlags == 4 && lastKnown[dreamlight].BuildId == "26987840",
        "the flags-6 baseline is replaced only by the finished build");
    Check(lastKnown[tf2].BuildId == "27245850" && lastKnown[stellaris].BuildId == "27144646", "the new builds are the baseline");
    Check(!SteamUpdateQueue.RecordProcessed(lastKnown, tf2,
            Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 6)),
        "a pending state is not written back over the finished baseline");
    Check(lastKnown[tf2].StateFlags == 4, "flags 6 did not replace the baseline");

    var again = SteamUpdateQueue.PartitionTriggered(part.Kept, current, lastKnown, _ => false);
    Check(again.Ready.Count == 0 && again.Drop.Count == 3 && again.Kept.Count == 0,
        "the finished build is not walked a second time");
    var queue = part.Kept.ToList();
    foreach (var key in part.Ready)
        Check(SteamUpdateQueue.RemoveQueued(queue, key), "completion removes " + key);
    Check(queue.Count == 0, "started keys leave the queue when the walk completes");
    Check(SteamUpdateQueue.DetectChanges(current, passSnapshot: null, lastKnown, _ => false, queue).Count == 0,
        "after that one walk, nothing is queued again");
    Check(SteamUpdateQueue.DecideTriggered(tf2, current[tf2], lastKnown[tf2]) == SteamUpdateQueue.TriggerDecision.Drop,
        "the finished build is not walked a second time");
}

static void QueuedCountStaysUntilSettled()
{
    const string readyKey = @"c:\program files (x86)\steam|440";
    const string heldKey = @"c:\program files (x86)\steam|281990";
    const string dropKey = @"c:\program files (x86)\steam|48240";
    const string excludedKey = @"c:\program files (x86)\steam|4000";
    var lastKnown = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [readyKey] = Fingerprint("Team Fortress 2", "26937511", "1795708261", "32362296548", 4),
        [heldKey] = Fingerprint("Stellaris", "26940520", "1796341031", "31602211251", 4),
        [dropKey] = Fingerprint("Anno 2070", "11514956", "1756479692", "4276585126", 6),
        [excludedKey] = Fingerprint("Garry's Mod", "1", "1", "1", 4),
    };
    var snap = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [readyKey] = Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 4),
        [heldKey] = Fingerprint("Stellaris", "26940520", "1796341031", "31602211251", 1030),
        [dropKey] = Fingerprint("Anno 2070", "11514956", "1756479692", "4276585126", 4),
        [excludedKey] = Fingerprint("Garry's Mod", "2", "1", "1", 4),
    };
    var pending = new List<string> { readyKey, heldKey, dropKey, excludedKey };
    bool Excluded(string key) => key.Equals(excludedKey, StringComparison.OrdinalIgnoreCase);

    // A and D. One ready key and one held key stay. The drop and the excluded key leave.
    var part = SteamUpdateQueue.PartitionTriggered(pending, snap, lastKnown, Excluded);
    Check(part.Ready.Count == 1 && part.Ready[0] == readyKey, "one ready key (flags 4, new buildid) starts");
    Check(part.Hold.Count == 1 && part.Hold[0] == heldKey, "flags 1030 stays held");
    Check(part.Drop.Count == 1 && part.Drop[0] == dropKey, "flags 6 back to 4 with the same buildid is dropped");
    Check(part.Kept.Count == 2 && part.Kept[0] == readyKey && part.Kept[1] == heldKey,
        "the ready key stays counted with the held key");
    Check(!part.Kept.Contains(dropKey) && !part.Kept.Contains(excludedKey),
        "a dropped key and an excluded key leave the queue");

    var unread = SteamUpdateQueue.PartitionTriggered(new[] { readyKey, excludedKey }, null, lastKnown, Excluded);
    Check(unread.Ready.Count == 0 && unread.Drop.Count == 0 && unread.Hold.Count == 1 && unread.Kept.Count == 1
        && unread.Kept[0] == readyKey,
        "when manifests cannot be read, a key that is not excluded stays queued and does not start");

    // B. The ready key becomes pending before its turn. GateWalk defers it; the queue does not gain a copy.
    var gate = SteamUpdateQueue.GateWalk(new[] { 6 });
    Check(!gate.Walk && gate.Requeue, "GateWalk defers flags 6");
    var queue = part.Kept.ToList();
    Check(!SteamUpdateQueue.LeaveQueued(queue, readyKey), "deferral does not add another entry");
    Check(!SteamUpdateQueue.LeaveQueued(queue, readyKey.ToUpperInvariant()), "deferral matches the key ignoring case");
    Check(queue.Count == 2 && queue[0] == readyKey && queue[1] == heldKey, "the count stays at two");

    snap[readyKey] = Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 6);
    var deferred = SteamUpdateQueue.PartitionTriggered(queue, snap, lastKnown, Excluded);
    Check(deferred.Ready.Count == 0 && deferred.Hold.Count == 2 && deferred.Kept.Count == 2
        && deferred.Kept.Contains(readyKey) && deferred.Kept.Contains(heldKey),
        "while it is pending the next sort holds it and does not walk it twice");

    snap[readyKey] = Fingerprint("Team Fortress 2", "27245850", "1795708261", "32362296548", 4);
    var once = SteamUpdateQueue.PartitionTriggered(deferred.Kept, snap, lastKnown, Excluded);
    Check(once.Ready.Count == 1 && once.Ready[0] == readyKey && once.Kept.Count == 2,
        "the deferred key walks once when the manifest settles");

    // C. Completing the ready key leaves the held key. Settling and completing the held key empties the queue.
    Check(SteamUpdateQueue.RecordProcessed(lastKnown, readyKey, snap[readyKey]), "the finished build is recorded");
    Check(SteamUpdateQueue.DecideTriggered(readyKey, snap[readyKey], lastKnown[readyKey]) == SteamUpdateQueue.TriggerDecision.Drop,
        "after completion the same build does not start again");
    queue = once.Kept.ToList();
    Check(SteamUpdateQueue.RemoveQueued(queue, readyKey), "completion removes the ready key");
    Check(SteamUpdateQueue.RemoveQueued(queue, readyKey.ToUpperInvariant()) == false, "a second remove finds nothing");
    Check(queue.Count == 1 && queue[0] == heldKey, "only the held key remains");
    var afterReady = SteamUpdateQueue.PartitionTriggered(queue, snap, lastKnown, Excluded);
    Check(afterReady.Ready.Count == 0 && afterReady.Hold.Count == 1 && afterReady.Kept.Count == 1 && afterReady.Kept[0] == heldKey,
        "the completed key is gone, so the next sort does not walk it");

    snap[heldKey] = Fingerprint("Stellaris", "27144646", "1796341031", "31602211251", 4);
    var heldReady = SteamUpdateQueue.PartitionTriggered(queue, snap, lastKnown, Excluded);
    Check(heldReady.Ready.Count == 1 && heldReady.Ready[0] == heldKey && heldReady.Kept.Count == 1,
        "the held key walks once when it settles on a new build");
    Check(SteamUpdateQueue.RecordProcessed(lastKnown, heldKey, snap[heldKey]), "the held key's finished build is recorded");
    Check(SteamUpdateQueue.RemoveQueued(heldReady.Kept, heldKey) && heldReady.Kept.Count == 0,
        "the queue is empty after the held key completes");

    var cased = new List<string> { readyKey.ToUpperInvariant(), readyKey };
    Check(SteamUpdateQueue.RemoveQueued(cased, readyKey) && cased.Count == 0, "RemoveQueued is case-insensitive");
}

static string AloftWorkshop(string timeLastFullCheck, string item111Manifest, string item111Updated, string needsUpdate = "0", string? extraItem = null)
{
    string second = extraItem ?? """
                "222"
                {
                    "size" "20"
                    "timeupdated" "100"
                    "timetouched" "100"
                    "manifest" "666"
                }
        """;
    return $$"""
        "AppWorkshop"
        {
            "appid" "1660080"
            "SizeOnDisk" "999"
            "NeedsUpdate" "{{needsUpdate}}"
            "NeedsDownload" "0"
            "TimeLastUpdated" "{{timeLastFullCheck}}"
            "TimeLastAppRan" "50"
            "TimeLastFullCheck" "{{timeLastFullCheck}}"
            "WorkshopItemsInstalled"
            {
                "111"
                {
                    "size" "10"
                    "timeupdated" "{{item111Updated}}"
                    "timetouched" "{{item111Updated}}"
                    "manifest" "{{item111Manifest}}"
                }
                {{second}}
            }
        }
        """;
}

static WorkshopQueue.AppView Aloft(string text, bool downloads = false, bool temp = false) =>
    WorkshopQueue.Parse(AloftKey, text, downloads, temp);

static void WorkshopStartupResaveQueuesNothing()
{
    var installed = Aloft(AloftWorkshop("100", "555", "100"));
    var resave = Aloft(AloftWorkshop("200", "555", "180"));
    Check(installed.Items["111"] == "555" && installed.Items["222"] == "666", "the fingerprint is the manifest ids");
    Check(!installed.Busy && !resave.Busy, "a resave with NeedsUpdate 0 is not a download");
    var seed = WorkshopQueue.Reconcile(new[] { installed }, null, hasBaseline: false, compressWorkshop: true, Array.Empty<string>(), _ => false);
    Check(seed.Seeded && seed.Queue.Count == 0, "the first sight of the file queues nothing");
    var again = WorkshopQueue.Reconcile(new[] { resave }, seed.Baseline, hasBaseline: true, compressWorkshop: true, Array.Empty<string>(), _ => false);
    Check(again.Queue.Count == 0, "TimeLastFullCheck, timeupdated and timetouched are not a change");
    var games = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [AloftKey] = Fingerprint("Aloft", "27062980", "1", "1", 4),
    };
    Check(SteamUpdateQueue.DetectChanges(games, null, games, _ => false, Array.Empty<string>()).Count == 0,
        "the resave does not queue Aloft");
}

static void WorkshopManifestChangeQueuesOnlyTheItem()
{
    var before = Aloft(AloftWorkshop("100", "555", "100"));
    var seed = WorkshopQueue.Reconcile(new[] { before }, null, false, true, Array.Empty<string>(), _ => false);
    var after = Aloft(AloftWorkshop("300", "777", "300"));
    var pending = new List<string>();
    var found = WorkshopQueue.Reconcile(new[] { after }, seed.Baseline, true, compressWorkshop: true, pending, _ => false);
    Check(found.Queue.Count == 1 && found.Queue[0].ItemId == "111" && found.Queue[0].Manifest == "777",
        "only the item whose manifest changed is queued");
    Check(found.Queue.TrueForAll(c => c.ItemId != "222"), "the unchanged item is not queued");
    string itemKey = WorkshopQueue.ItemKey(AloftKey, "111");
    Check(SteamUpdateQueue.LeaveQueued(pending, itemKey), "the queue entry is the item, not the game");
    Check(!pending.Contains(AloftKey), "the game key is not queued");
    var folders = WorkshopQueue.FoldersToWalk(true, AloftSteamApps, "1660080", new[] { "111" });
    string expected = Path.Combine(AloftSteamApps, "workshop", "content", "1660080", "111");
    Check(folders.Count == 1 && folders[0] == expected, "the walk is that item's folder: " + string.Join(", ", folders));
    Check(!folders[0].Contains(Path.Combine("common", "Aloft")), "the game install is not walked");
    var games = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase)
    {
        [AloftKey] = Fingerprint("Aloft", "27062980", "1", "1", 4),
    };
    Check(SteamUpdateQueue.DetectChanges(games, null, games, _ => false, Array.Empty<string>()).Count == 0,
        "the manifest change does not queue the game");
}

static void WorkshopChangeDoesNotQueueTheGame()
{
    var game = Fingerprint("Aloft", "27062980", "1", "1", 4);
    var games = new Dictionary<string, SteamGameState>(StringComparer.OrdinalIgnoreCase) { [AloftKey] = game };
    var removed = Aloft(AloftWorkshop("100", "555", "100", extraItem: ""));
    var seed = WorkshopQueue.Reconcile(new[] { Aloft(AloftWorkshop("100", "555", "100")) }, null, false, true, Array.Empty<string>(), _ => false);
    var after = WorkshopQueue.Reconcile(new[] { removed }, seed.Baseline, true, true, Array.Empty<string>(), _ => false);
    Check(after.Queue.Count == 0, "a removed item is not queued");
    Check(after.Baseline[AloftKey].Items.ContainsKey("111") && !after.Baseline[AloftKey].Items.ContainsKey("222"),
        "the removed item is dropped from the baseline");
    Check(SteamUpdateQueue.DetectChanges(games, null, games, _ => false, Array.Empty<string>()).Count == 0,
        "adding, changing or removing a workshop item does not queue the game");
    Check(SteamUpdateQueue.ShouldQueue(4, knownSame: true, hasLastKnownBaseline: true, gameLogBuildMatches: false, excluded: false, alreadyPending: false) == false,
        "an unchanged game stays unqueued");
}

static void WorkshopCompressionOffSkipsWalks()
{
    Check(!new AppSettings().CompressWorkshop, "the settings.json flag defaults to off");
    var before = Aloft(AloftWorkshop("100", "555", "100"));
    var seed = WorkshopQueue.Reconcile(new[] { before }, null, false, compressWorkshop: false, Array.Empty<string>(), _ => false);
    var changed = Aloft(AloftWorkshop("400", "999", "400"));
    var found = WorkshopQueue.Reconcile(new[] { changed }, seed.Baseline, true, compressWorkshop: false, Array.Empty<string>(), _ => false);
    Check(seed.Queue.Count == 0 && found.Queue.Count == 0, "the flag off queues nothing, including a new manifest");
    Check(WorkshopQueue.FoldersToWalk(false, AloftSteamApps, "1660080", new[] { "111", "222" }).Count == 0,
        "the flag off yields no workshop folders to walk");
    var on = WorkshopQueue.FoldersToWalk(true, AloftSteamApps, "1660080", new[] { "111" });
    Check(on.Count == 1 && on[0].EndsWith(Path.Combine("1660080", "111")), "the flag on walks only the listed item");
}

static void WorkshopNeedsUpdateDefersTheItem()
{
    var settled = Aloft(AloftWorkshop("100", "555", "100"));
    var seed = WorkshopQueue.Reconcile(new[] { settled }, null, false, true, Array.Empty<string>(), _ => false);
    var busy = Aloft(AloftWorkshop("500", "888", "500", needsUpdate: "1"));
    Check(busy.Busy && busy.Items["111"] == "888", "NeedsUpdate 1 is parsed, and the new manifest is visible");
    var held = WorkshopQueue.Reconcile(new[] { busy }, seed.Baseline, true, true, Array.Empty<string>(), _ => false);
    Check(held.Queue.Count == 0, "NeedsUpdate 1 defers the item");
    Check(held.Baseline[AloftKey].Items["111"] == "555", "the deferred manifest is not written as settled");
    var downloading = Aloft(AloftWorkshop("100", "555", "100"), downloads: true);
    var temp = Aloft(AloftWorkshop("100", "888", "100"), temp: true);
    Check(downloading.Busy && temp.Busy, "files in workshop\\downloads or workshop\\temp defer the app");
    Check(WorkshopQueue.Reconcile(new[] { downloading }, seed.Baseline, true, true, Array.Empty<string>(), _ => false).Queue.Count == 0,
        "a download folder with files queues nothing");
    var clear = Aloft(AloftWorkshop("500", "888", "500"));
    var ready = WorkshopQueue.Reconcile(new[] { clear }, seed.Baseline, true, true, Array.Empty<string>(), _ => false);
    Check(ready.Queue.Count == 1 && ready.Queue[0].ItemId == "111" && ready.Queue[0].Manifest == "888",
        "the item is queued once NeedsUpdate clears");
}

static void WorkshopUpgradeSeedQueuesNothing()
{
    var current = Aloft(AloftWorkshop("100", "555", "100"));
    var seeded = WorkshopQueue.Reconcile(new[] { current }, baseline: null, hasBaseline: false, compressWorkshop: true, Array.Empty<string>(), _ => false);
    Check(seeded.Seeded && seeded.Queue.Count == 0, "upgrade records the current manifests and queues nothing");
    Check(seeded.Baseline[AloftKey].Items["111"] == "555" && seeded.Baseline[AloftKey].Items["222"] == "666",
        "the seed is the manifest set");
    var resave = Aloft(AloftWorkshop("999", "555", "999"));
    var next = WorkshopQueue.Reconcile(new[] { resave }, seeded.Baseline, hasBaseline: true, compressWorkshop: false, Array.Empty<string>(), _ => false);
    Check(!next.Seeded && next.Queue.Count == 0, "after the seed, a timestamp resave still queues nothing");
    var state = new RunState();
    Check(!state.HasWorkshopBaseline && state.PendingWorkshopKeys.Count == 0, "an older state.json has no workshop baseline and an empty item queue");
}

static (List<InstallLayout.Walk> Walks, (int Done, int Total, int Excluded) Counts) CountDiscovered(AcfInfo acf)
{
    string root = Path.Combine(Path.GetTempPath(), "lzxcount-" + Guid.NewGuid().ToString("N"));
    string apps = Path.Combine(root, "steamapps");
    try
    {
        Directory.CreateDirectory(Path.Combine(apps, "common", acf.InstallDir));
        var walks = InstallLayout.Walks(InstallLayout.DiscoverApps(root, apps, new[] { acf }, Directory.Exists));
        var counts = InstallStats.Counts(walks.Select(_ => new InstallStats.UnitCount(false, true)));
        return (walks, counts);
    }
    finally { try { Directory.Delete(root, true); } catch { } }
}

sealed class FakeLinkHost : IInstanceLinkHost
{
    public Version Running { get; set; } = new(0, 0, 0, 0);
    public AppFlavor RunningFlavor { get; set; } = AppFlavor.SelfContained;
    public Version? Pending { get; set; }
    public AppFlavor? PendingFlavor { get; set; }
    public int Shown;
    public OfferResult Offer = OfferResult.Invalid;
    public Version? OfferedVersion;
    public string OfferedDir = "";
    public void ShowWindow(string reason) => Shown++;
    public OfferResult OfferStaged(Version version, string dir) { OfferedVersion = version; OfferedDir = dir; return Offer; }
}

sealed class FakeUpdateHost : IUpdateHost
{
    private readonly List<string> _events;
    public FakeUpdateHost(List<string> events) => _events = events;
    public volatile bool Open;
    public bool WindowOpen { get => Open; set => Open = value; }
    public bool AutoInstallAllowed { get; set; } = true;
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Add(string e) { lock (_events) _events.Add(e); }
    public void BeginHold(string tag) => Add("hold");
    public Task WaitUntilHeldAsync(CancellationToken ct) { Add("wait-held"); return Held.Task.WaitAsync(ct); }
    public void EndHold(string reason) => Add("end-hold");
    public void SaveState() => Add("save");
}

/// <summary>A tiny HTTP server for download tests: serves one payload, honors Range, and can drop or trickle.</summary>
sealed class TestFileServer : IDisposable
{
    readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
    readonly byte[] _payload;
    public int Requests, RangeRequests;
    public Func<int, int>? DropAfterBytes;   // request number -> bytes to send before closing (null = all)
    public int TrickleChunk, TrickleDelayMs; // send slowly in chunks
    public string Url => $"http://127.0.0.1:{((System.Net.IPEndPoint)_listener.LocalEndpoint).Port}/file";

    public TestFileServer(byte[] payload)
    {
        _payload = payload;
        _listener.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (true)
        {
            System.Net.Sockets.TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); } catch { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    async Task Serve(System.Net.Sockets.TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
        long from = 0;
        string? line;
        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
            if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                from = long.Parse(line["Range: bytes=".Length..].TrimEnd('-').Split('-')[0]);
        int n = Interlocked.Increment(ref Requests);
        if (from > 0) Interlocked.Increment(ref RangeRequests);
        long len = _payload.Length - from;
        string head = from > 0
            ? $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {from}-{_payload.Length - 1}/{_payload.Length}\r\nConnection: close\r\n\r\n"
            : $"HTTP/1.1 200 OK\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head));
        int limit = DropAfterBytes?.Invoke(n) ?? int.MaxValue;
        int sent = 0;
        for (long pos = from; pos < _payload.Length && sent < limit; )
        {
            int chunk = (int)Math.Min(TrickleChunk > 0 ? TrickleChunk : 65536, Math.Min(_payload.Length - pos, limit - sent));
            await stream.WriteAsync(_payload.AsMemory((int)pos, chunk));
            await stream.FlushAsync();
            pos += chunk;
            sent += chunk;
            if (TrickleDelayMs > 0) await Task.Delay(TrickleDelayMs);
        }
        if (sent < len) client.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0); // abort: connection reset
    }

    public void Dispose() => _listener.Stop();
}
