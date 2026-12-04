namespace SteamLZXTray;

/// <summary>
/// Real Total figures. Each game has its own measured figure (files currently WOF-LZX compressed, logical minus size on
/// disk); Total is the sum, so it cannot drift. A game is re-measured whenever it is walked (a Steam update, a full scan,
/// a first pass); excluded and uninstalled games drop to 0; per-file verified savings only add between measurements.
/// </summary>
internal sealed partial class Engine
{
    private int _measureTick;

    /// <summary>Per-file throttle for measuring: honours Stop, Run Now and an explicit Pause.</summary>
    private bool MeasureProceed()
    {
        if ((++_measureTick & 63) != 0) return !Halting;
        return !ShouldAbort && WaitUnlessPaused();
    }

    /// <summary>Measure every content folder of a walk once. A busy workshop download is left out. False if interrupted.</summary>
    private bool MeasureUnit(WorkUnit u, out GameSavings result)
    {
        long files = 0, saved = 0;
        foreach (var root in UnitRoots(u))
        {
            if (WorkshopRootBusy(u, root)) continue;
            if (!FileOps.MeasureDir(root, u.Recursive, MeasureProceed, ref files, ref saved))
            {
                result = new GameSavings();
                return false;
            }
        }
        result = new GameSavings { Files = files, SavedBytes = saved };
        return true;
    }

    /// <summary>Measure a game and record its figure on the canonical key only. False if interrupted (nothing recorded).</summary>
    private bool MeasureAndRecord(WorkUnit u)
    {
        if (!MeasureUnit(u, out var measured)) return false;
        var keys = u.AppKeys.Count > 0 ? u.AppKeys : new List<string> { u.Key };
        lock (_lock)
        {
            InstallStats.StoreGroupSavings(_state.GameSavings, u.Key, keys, measured);
            _state.Save();
        }
        Log.Write($"{u.DisplayName}: {measured.Files:N0} file(s) compressed, {Fmt.Bytes(measured.SavedBytes)} saved (measured).");
        return true;
    }

    /// <summary>Set (or with null, zero out) a game's figure and save.</summary>
    private void SetGameSavings(string key, GameSavings? value)
    {
        lock (_lock)
        {
            bool had = _state.GameSavings.ContainsKey(key);
            if (value == null) { if (!had) return; _state.GameSavings.Remove(key); }
            else _state.GameSavings[key] = value;   // a measured 0 is kept so the game is not re-measured at every start
            _state.Save();
        }
    }

    /// <summary>A verified per-file saving from a normal pass, added to the game being walked (replaced by the exact measurement when the game finishes).</summary>
    private void AddGameSaved(long saved)
    {
        string? key = _state.CurrentUnitKey;
        if (key == null) return;
        if (!_state.GameSavings.TryGetValue(key, out var g)) _state.GameSavings[key] = g = new GameSavings();
        g.Files++;
        g.SavedBytes += saved;
    }

    /// <summary>Drop figures for uninstalled games (same conservative rules as exclusion pruning) and for excluded games with no decompress pending.</summary>
    private void PruneSavings(List<LibraryInfo> libs, List<WorkUnit> units, AppSettings settings)
    {
        var keep = LibraryDiscovery.ExclusionKeepKeys(libs, settings);
        var catalogued = LibraryDiscovery.CataloguedSteamLibraryPaths(libs);
        bool steamFound = LibraryDiscovery.FindSteamPath() != null || libs.Any(l => l.Kind == LibraryKind.Steam);
        lock (_lock)
        {
            var drop = new HashSet<string>(AppSettings.KeysToPrune(_state.GameSavings.Keys.ToList(), keep, catalogued, steamFound), StringComparer.OrdinalIgnoreCase);
            foreach (var u in units)
            {
                if (!LibraryDiscovery.IsUnitExcluded(settings, u)) continue;
                var keys = u.AppKeys.Count > 0 ? u.AppKeys : new List<string> { u.Key };
                foreach (var k in keys)
                    if (!_state.IsDecompressPending(k)) drop.Add(k);
            }
            int n = _state.GameSavings.Keys.Count(k => drop.Contains(k));
            if (n == 0) return;
            foreach (var k in _state.GameSavings.Keys.Where(k => drop.Contains(k)).ToList()) _state.GameSavings.Remove(k);
            _state.Save();
        }
    }

    /// <summary>Measure fully installed, non-excluded games that have no figure yet (first run after the baseline upgrade, new games).</summary>
    private void MeasureMissingSavings(List<WorkUnit>? knownUnits = null)
    {
        var settings = Settings;
        var units = knownUnits;
        if (units == null)
        {
            var libs = LibraryDiscovery.Discover(settings);
            units = LibraryDiscovery.BuildUnits(libs);
        }
        List<WorkUnit> todo;
        lock (_lock)
            todo = units.Where(u => (u.Apps.Count == 0 || u.Apps.Any(a => SteamGameState.IsFullyInstalled(a.StateFlags)))
                                    && !LibraryDiscovery.IsUnitExcluded(settings, u)
                                    && !_state.GameSavings.ContainsKey(u.Key)).ToList();
        if (todo.Count == 0) return;
        Log.Write($"Measuring saved space for {todo.Count} game(s) with no figure yet.");
        foreach (var u in todo)
        {
            if (ShouldAbort) return;
            lock (_lock) { _curGame = u.DisplayName; _curFile = "(measuring)"; _curLib = u.Library.Path; _curVolume = u.Library.VolumeRoot; }
            if (!MeasureUnit(u, out var gs)) break;
            // Record even a 0 result as "measured" so it is not re-measured every start.
            lock (_lock) { _state.GameSavings[u.Key] = gs; _state.Save(); }
        }
        lock (_lock) { _curGame = _curFile = _curLib = _curVolume = ""; }
    }
}
