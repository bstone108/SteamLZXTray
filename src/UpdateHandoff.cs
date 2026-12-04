namespace SteamLZXTray;

/// <summary>A downloaded, hash-verified release waiting to be installed.</summary>
internal sealed record StagedUpdate(string Tag, string Dir)
{
    public string Exe => Path.Combine(Dir, "SteamLZXTray.exe");
    public string Sums => Path.Combine(Dir, "SHA256SUMS.txt");
}

/// <summary>What the update handoff needs from the running app (the tray context implements it).</summary>
internal interface IUpdateHost
{
    /// <summary>True while the main window is shown.</summary>
    bool WindowOpen { get; }
    /// <summary>Settings: install updates automatically.</summary>
    bool AutoInstallAllowed { get; }
    /// <summary>Stop taking new work at the next file boundary and keep the window on the Status page.</summary>
    void BeginHold(string tag);
    /// <summary>Completes once the current file is finished and the worker is parked. No timeout: a file can take an hour.</summary>
    Task WaitUntilHeldAsync(CancellationToken ct);
    /// <summary>The handoff did not happen: resume work and unlock the window.</summary>
    void EndHold(string reason);
    /// <summary>Flush run state to disk.</summary>
    void SaveState();
}

internal enum HandoffOutcome
{
    /// <summary>Automatic install was turned off while waiting for the window to close; nothing was paused.</summary>
    Abandoned,
    /// <summary>The staged exe no longer matched SHA256SUMS.txt right before launch; work resumed.</summary>
    VerifyFailed,
    /// <summary>The installer could not be started, or ended without stopping this instance; work resumed.
    /// (A successful handoff never returns: the installer stops this process, which cancels RunAsync.)</summary>
    LaunchFailed,
    /// <summary>The native installer ran and reported that no release has anything for this copy (exit code
    /// <see cref="UpdateHandoff.NothingToInstallExitCode"/>); work resumed. Don't relaunch it until a newer release.</summary>
    NothingToInstall,
}

/// <summary>
/// One update handoff, in this fixed order: (staged and verified already) -> wait for the main window to be closed
/// (skipped for --update, "Install now" and a handoff resumed at startup) -> pause at the next file boundary and wait,
/// with no timeout, for the current file to finish -> re-verify the staged exe -> launch it with --update.
/// The installer is started only once this instance is already paused, so it never has to ask a busy copy to stop.
/// </summary>
internal sealed class UpdateHandoff
{
    /// <summary>Native installer exit code for "nothing to install" (EXIT_NOTHING_TO_INSTALL in installer/release_logic.h).</summary>
    public const int NothingToInstallExitCode = 3;

    private readonly IUpdateHost _host;
    private readonly Func<StagedUpdate, bool> _verify;
    private readonly Func<StagedUpdate, Task<int>?> _launch;
    private readonly Action<string> _status;
    private readonly TimeSpan _poll;
    private readonly object _lock = new();
    private StagedUpdate _update;   // guarded by _lock; a higher version may replace it until committed
    private bool _holding, _committed; // guarded by _lock
    private volatile bool _skipWindowWait;

    /// <param name="verify">True if the staged exe still matches its SHA256SUMS.txt.</param>
    /// <param name="launch">Starts the installer; returns a task that completes with its exit code when it exits, or null if it could not start.</param>
    /// <param name="status">Shows (and logs) progress in the Status page's Update row.</param>
    public UpdateHandoff(StagedUpdate update, IUpdateHost host, Func<StagedUpdate, bool> verify, Func<StagedUpdate, Task<int>?> launch,
        Action<string> status, TimeSpan? windowPoll = null)
    {
        _update = update;
        _host = host;
        _verify = verify;
        _launch = launch;
        _status = status;
        _poll = windowPoll ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>The update this handoff will install (a higher version can replace it until the launch is committed).</summary>
    public StagedUpdate Update { get { lock (_lock) return _update; } }

    /// <summary>True once the staged exe is being verified and launched (or the handoff ended): it can no longer be replaced.</summary>
    public bool Committed { get { lock (_lock) return _committed; } }

    /// <summary>--update / Install now: don't wait for the window to close (the window is still locked to Status once paused).</summary>
    public void SkipWindowWait() => _skipWindowWait = true;

    /// <summary>
    /// Switch to a higher version staged meanwhile (keep the higher one). False once committed; the caller then waits for
    /// this handoff to finish. The pause, if already in place, carries over.
    /// </summary>
    public bool TryReplace(StagedUpdate higher, bool skipWindowWait)
    {
        bool holding;
        lock (_lock)
        {
            if (_committed) return false;
            _update = higher;
            holding = _holding;
        }
        if (skipWindowWait) SkipWindowWait();
        if (holding) _host.BeginHold(higher.Tag); // the status shows the new version
        return true;
    }

    /// <summary>Runs the handoff. Cancellation (app exiting) stops it without resuming work.</summary>
    public async Task<HandoffOutcome> RunAsync(CancellationToken ct)
    {
        // 1. Wait for the window to be closed.
        string announced = "";
        while (!_skipWindowWait && _host.WindowOpen)
        {
            if (!_host.AutoInstallAllowed) return Abandon(Update.Tag);
            if (announced != Update.Tag) { announced = Update.Tag; _status($"{announced} downloaded and verified; will install when the window is closed"); }
            await Task.Delay(_poll, ct);
        }
        if (!_skipWindowWait && !_host.AutoInstallAllowed) return Abandon(Update.Tag);

        // 2. Pause: no new queue items; wait for Windows to finish the current file.
        string tag;
        lock (_lock) { _holding = true; tag = _update.Tag; }
        _status($"{tag} ready; waiting for the current file to finish before exiting for the update");
        _host.BeginHold(tag);
        await _host.WaitUntilHeldAsync(ct);

        // 3. Commit to the highest staged version, then re-verify it right before launch (it may have changed meanwhile).
        StagedUpdate update;
        lock (_lock) { _committed = true; update = _update; }
        tag = update.Tag;
        if (!_verify(update))
        {
            _status($"{tag} staged copy failed re-verification; discarded and resumed work");
            _host.EndHold("staged update failed re-verification");
            return HandoffOutcome.VerifyFailed;
        }

        // 4. Hand off.
        _host.SaveState();
        _status($"{tag}: paused for update (current file finished); starting the installer");
        var installerExited = _launch(update);
        if (installerExited == null)
        {
            _host.EndHold("the installer could not be started");
            return HandoffOutcome.LaunchFailed;
        }
        _status($"{tag}: paused for update; installer started, exiting");

        // The installer stops this instance; it only ends first if something went wrong (or it found nothing to install).
        int exitCode = await installerExited.WaitAsync(ct);
        if (exitCode == NothingToInstallExitCode)
        {
            _status($"{tag}: the installer found nothing to install for this copy; resumed work, waiting for a newer release");
            _host.EndHold("the installer found nothing to install");
            return HandoffOutcome.NothingToInstall;
        }
        _status($"{tag}: the installer ended without completing the update; resumed work");
        _host.EndHold("the installer ended without completing the update");
        return HandoffOutcome.LaunchFailed;
    }

    private HandoffOutcome Abandon(string tag)
    {
        lock (_lock) _committed = true; // finished: a later offer starts a new handoff instead of joining this one
        _status($"{tag} staged; automatic install was turned off, not installing");
        return HandoffOutcome.Abandoned;
    }
}
