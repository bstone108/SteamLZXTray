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
}

/// <summary>
/// One update handoff, in this fixed order: (staged and verified already) -> wait for the main window to be closed
/// (skipped for --update, "Install now" and a handoff resumed at startup) -> pause at the next file boundary and wait,
/// with no timeout, for the current file to finish -> re-verify the staged exe -> launch it with --update.
/// The installer is started only once this instance is already paused, so it never has to ask a busy copy to stop.
/// </summary>
internal sealed class UpdateHandoff
{
    private readonly IUpdateHost _host;
    private readonly Func<StagedUpdate, bool> _verify;
    private readonly Func<StagedUpdate, Task?> _launch;
    private readonly Action<string> _status;
    private readonly TimeSpan _poll;
    private volatile bool _skipWindowWait;

    /// <param name="verify">True if the staged exe still matches its SHA256SUMS.txt.</param>
    /// <param name="launch">Starts the installer; returns a task that completes when it exits, or null if it could not start.</param>
    /// <param name="status">Shows (and logs) progress in the Status page's Update row.</param>
    public UpdateHandoff(StagedUpdate update, IUpdateHost host, Func<StagedUpdate, bool> verify, Func<StagedUpdate, Task?> launch,
        Action<string> status, TimeSpan? windowPoll = null)
    {
        Update = update;
        _host = host;
        _verify = verify;
        _launch = launch;
        _status = status;
        _poll = windowPoll ?? TimeSpan.FromSeconds(1);
    }

    public StagedUpdate Update { get; }

    /// <summary>--update / Install now: don't wait for the window to close (the window is still locked to Status once paused).</summary>
    public void SkipWindowWait() => _skipWindowWait = true;

    /// <summary>Runs the handoff. Cancellation (app exiting) stops it without resuming work.</summary>
    public async Task<HandoffOutcome> RunAsync(CancellationToken ct)
    {
        string tag = Update.Tag;

        // 1. Wait for the window to be closed.
        bool announced = false;
        while (!_skipWindowWait && _host.WindowOpen)
        {
            if (!_host.AutoInstallAllowed) return Abandon(tag);
            if (!announced) { _status($"{tag} downloaded and verified; will install when the window is closed"); announced = true; }
            await Task.Delay(_poll, ct);
        }
        if (!_skipWindowWait && !_host.AutoInstallAllowed) return Abandon(tag);

        // 2. Pause: no new queue items; wait for Windows to finish the current file.
        _status($"{tag} ready; waiting for the current file to finish before exiting for the update");
        _host.BeginHold(tag);
        await _host.WaitUntilHeldAsync(ct);

        // 3. Re-verify right before launch (the file may have changed while we waited).
        if (!_verify(Update))
        {
            _status($"{tag} staged copy failed re-verification; discarded and resumed work");
            _host.EndHold("staged update failed re-verification");
            return HandoffOutcome.VerifyFailed;
        }

        // 4. Hand off.
        _host.SaveState();
        _status($"{tag}: paused for update (current file finished); starting the installer");
        var installerExited = _launch(Update);
        if (installerExited == null)
        {
            _host.EndHold("the installer could not be started");
            return HandoffOutcome.LaunchFailed;
        }
        _status($"{tag}: paused for update; installer started, exiting");

        // The installer stops this instance; it only ends first if something went wrong.
        await installerExited.WaitAsync(ct);
        _status($"{tag}: the installer ended without completing the update; resumed work");
        _host.EndHold("the installer ended without completing the update");
        return HandoffOutcome.LaunchFailed;
    }

    private HandoffOutcome Abandon(string tag)
    {
        _status($"{tag} staged; automatic install was turned off, not installing");
        return HandoffOutcome.Abandoned;
    }
}
