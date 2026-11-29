namespace SteamLZXTray;

/// <summary>
/// Stopping at a file boundary, for exit, for an update handoff, and for data from a newer version (see <see cref="DataGuard"/>). A file being compressed is inside a kernel call
/// that can't be interrupted (an hour on a huge file is possible), so nothing here has a timeout: the worker finishes
/// the current file, takes no new work, saves its position and then exits (exit) or parks (update hold).
/// </summary>
internal sealed partial class Engine
{
    private volatile bool _updateHold, _newerDataHold, _workerStarted;
    private string _updateHoldTag = "", _newerDataVersion = ""; // guarded by _lock
    private readonly ManualResetEventSlim _parked = new(false);

    /// <summary>The worker must park (no work at all) until this clears or the app exits.</summary>
    private bool MustPark => _updateHold || _newerDataHold;

    /// <summary>Stop at the next file boundary: exiting, or parking.</summary>
    private bool Halting => _stop || MustPark;

    /// <summary>
    /// The data folder belongs to a newer version: pause for good (nothing would be saved anyway). Only an update to that
    /// version (or a newer one) clears it, by replacing this process.
    /// </summary>
    public void HoldForNewerData(Version newer)
    {
        lock (_lock) _newerDataVersion = Versions.Format(newer);
        if (_newerDataHold) return;
        _newerDataHold = true;
        Log.Write($"Paused: the data is from newer version {Versions.Format(newer)}; no work until version {Versions.Format(newer)} or later is installed.");
        _wake.Set();
    }

    /// <summary>Update handoff: take no new work and park the worker after the current file. Safe before <see cref="Start"/>.</summary>
    public void HoldForUpdate(string tag)
    {
        string current;
        lock (_lock) { _updateHoldTag = tag; current = _curFile; }
        if (_updateHold) return;
        _updateHold = true;
        Log.Write($"Update {tag}: pausing for the update; no new work, waiting for the current file to finish" + (current.Length > 0 ? $" ({current})." : "."));
        _wake.Set();
    }

    /// <summary>The handoff did not happen: resume normal work.</summary>
    public void ReleaseUpdateHold(string reason)
    {
        if (!_updateHold) return;
        _updateHold = false;
        Log.Write($"Update hold released ({reason}); resuming work.");
        _wake.Set();
    }

    /// <summary>Completes once the worker is parked for the update (current file finished), or has stopped.</summary>
    public Task WaitUntilParkedAsync(CancellationToken ct) => Task.Run(() =>
    {
        while (!_parked.Wait(TimeSpan.FromSeconds(1), ct))
            if (_workerStarted && !_worker.IsAlive) return;
    }, ct);

    /// <summary>Exit: stop at the next file boundary (see <see cref="WhenStoppedAsync"/>).</summary>
    public void BeginStop()
    {
        if (_stop) return;
        _stop = true;
        string current;
        lock (_lock) current = _curFile;
        if (_worker.IsAlive)
            Log.Write($"Exit: waiting for the current file to finish{(current.Length > 0 ? " (" + current + ")" : "")}...");
        _wake.Set();
    }

    /// <summary>Completes when the worker has stopped (after the current file). Call <see cref="BeginStop"/> first.</summary>
    public Task WhenStoppedAsync() => _workerStarted ? Task.Run(() => _worker.Join()) : Task.CompletedTask;

    /// <summary>Worker thread: wait here, with run state saved, until the process exits or every hold is released.</summary>
    private void Park()
    {
        string tag;
        lock (_lock)
        {
            _state.Save();
            _curFile = "";
            tag = _updateHoldTag;
        }
        SetPhase(Phase.Paused, "Paused");
        if (_updateHold) Log.Write($"Update {tag}: paused for the update (current file finished, position saved).");
        _parked.Set();
        while (MustPark && !_stop) _wake.WaitOne(1000);
        _parked.Reset();
    }

    /// <summary>Caller holds _lock. The Status page's "Waiting for" text while stopping or holding; "" otherwise.</summary>
    private string HaltNotice()
    {
        if (_stop && _workerStarted && _worker.IsAlive) return "Exiting: waiting for the current file to finish";
        if (!_updateHold)
            return _newerDataHold ? $"Paused: settings are from newer version {_newerDataVersion}; install {_newerDataVersion} or later" : "";
        return _parked.IsSet
            ? $"Paused for update {_updateHoldTag}: current file finished, handing off"
            : $"Update {_updateHoldTag}: waiting for the current file to finish before exiting";
    }
}
