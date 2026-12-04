using Microsoft.Win32;

namespace SteamLZXTray;

/// <summary>
/// Tray-only application context. The window is created hidden and shown on icon click.
/// Also the host of an update handoff (<see cref="IUpdateHost"/>: pausing the engine and locking the window to Status),
/// of the single-instance link (<see cref="IInstanceLinkHost"/>: version exchange with a copy launched by hand), and the
/// reaction to data from a newer version (<see cref="DataGuard"/>: pause, update or warn).
/// </summary>
internal sealed class TrayContext : ApplicationContext, IUpdateHost, IInstanceLinkHost
{
    private readonly NotifyIcon _tray;
    private readonly IconSet _icons = new();
    private readonly Engine _engine;
    private readonly Updater _updater;
    private readonly MainForm _form;
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 80 };
    private readonly ToolStripMenuItem _miPause;
    private readonly RegisteredWaitHandle _showWait;
    private readonly RegisteredWaitHandle _updateWait;
    private readonly RegisteredWaitHandle _exitWait;
    private readonly InstanceLinkServer _link;
    private int _newerDataHandled;
    private bool _exiting;
    private int _frame;
    private Icon? _currentIcon;
    private string _lastTip = "";

    public TrayContext(AppSettings settings, EventWaitHandle showEvent, EventWaitHandle updateEvent, EventWaitHandle exitEvent, string? postInstall, bool updateNow)
    {
        _engine = new Engine(settings);
        _updater = new Updater(this);
        _form = new MainForm(_engine, _icons.Idle) { ExitRequested = ExitApp, Updater = _updater };
        _ = _form.Handle; // create handle (hidden) so BeginInvoke works

        // A staged update whose handoff never finished (killed, reboot): hold the engine before it starts, so no work
        // resumes on this old version; the handoff runs first and the new version carries on.
        var unfinished = Updater.FindUnfinishedHandoff();
        if (unfinished != null) BeginHold(unfinished.Tag);
        // Data from a newer version: no work at all (nothing could be saved); the recovery starts once the tray is up.
        var newerData = DataGuard.NewerVersion;
        if (newerData != null) _engine.HoldForNewerData(newerData);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Run Now", null, (_, _) => _engine.RunNow());
        _miPause = new ToolStripMenuItem("Pause", null, (_, _) => _engine.SetPaused(!_engine.Paused));
        menu.Items.Add(_miPause);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        menu.Opening += (_, _) => _miPause.Text = _engine.Paused ? "Resume" : "Pause";

        _tray = new NotifyIcon { Icon = _icons.Idle, Text = "Steam LZX Tray", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

        _showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
        {
            try { _form.BeginInvoke(new Action(ShowWindow)); } catch { }
        }, null, Timeout.Infinite, false);

        // "SteamLZXTray.exe --update" run while we are already running: update right now.
        _updateWait = ThreadPool.RegisterWaitForSingleObject(updateEvent, (_, _) => UpdateNow(), null, Timeout.Infinite, false);

        // Installer/updater asks us to save state and exit so it can replace the exe.
        _exitWait = ThreadPool.RegisterWaitForSingleObject(exitEvent, (_, _) =>
        {
            Log.Write("Exit requested by installer/updater.");
            try { _form.BeginInvoke(new Action(ExitApp)); } catch { }
        }, null, Timeout.Infinite, true);

        SystemEvents.SessionEnding += OnSessionEnding;
        _anim.Tick += (_, _) => Animate();
        _anim.Start();
        _engine.Start();
        if (unfinished != null) _updater.ResumeHandoff(unfinished);
        _link = new InstanceLinkServer(InstanceLink.PipeName, this);
        DataGuard.NewerDataFound += v => ThreadPool.QueueUserWorkItem(_ => OnNewerData(v));
        if (newerData != null) OnNewerData(newerData);

        _updater.UpdateAvailable += tag =>
        {
            try { _form.BeginInvoke(new Action(() => _tray.ShowBalloonTip(6000, "Steam LZX Tray", $"Update {tag} is available. Open Settings to install it.", ToolTipIcon.Info))); } catch { }
        };

        if (updateNow) UpdateNow();

        // Right after an update (and on every start): remove old binaries and staged copies. Delayed so the installer that
        // started us has exited; anything still in use is retried once more later.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                if (!Updater.CleanupLeftovers()) return;
                await Task.Delay(TimeSpan.FromMinutes(2));
                Updater.CleanupLeftovers();
            }
            catch (Exception ex) { Log.Write("Cleanup failed: " + ex.Message); }
        });

        if (postInstall != null)
        {
            bool updated = postInstall.Equals("update", StringComparison.OrdinalIgnoreCase);
            string msg = updated ? $"Updated to {AppInfo.Version}." : $"Installed {AppInfo.Version}. Click the tray icon for status and settings.";
            Log.Write("Post-install: " + msg);
            _tray.ShowBalloonTip(6000, "Steam LZX Tray", msg, ToolTipIcon.Info);
        }
    }

    /// <summary>
    /// --update: check, download and verify the latest release now (no timer) and hand off without waiting for the window
    /// to close. It still pauses and waits for the current file to finish before the installer is started.
    /// </summary>
    private void UpdateNow()
    {
        Log.Write("--update: checking for the latest release now.");
        _ = Task.Run(async () =>
        {
            try { await _updater.CheckAsync(forceInstall: true); }
            catch (Exception ex) { Log.Write("--update failed: " + ex.Message); }
        });
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e) => _engine.SaveNow();

    // ------------------------------------------------------------------ IUpdateHost

    public bool WindowOpen => _form.IsShown;
    public bool AutoInstallAllowed => _engine.Settings.AutoInstallUpdates;

    public void BeginHold(string tag)
    {
        _engine.HoldForUpdate(tag);
        _form.SetStatusLock(true);
    }

    public Task WaitUntilHeldAsync(CancellationToken ct) => _engine.WaitUntilParkedAsync(ct);

    public void EndHold(string reason)
    {
        _engine.ReleaseUpdateHold(reason);
        _form.SetStatusLock(false);
    }

    public void SaveState() => _engine.SaveNow(); // never throws

    // ------------------------------------------------------------------ IInstanceLinkHost

    public Version Running => Updater.RunningVersion;
    public AppFlavor RunningFlavor => AppInfo.Flavor;
    public Version? Pending => _updater.PendingVersion;
    public AppFlavor? PendingFlavor => _updater.PendingFlavor;

    public void ShowWindow(string reason)
    {
        Log.Write($"Instance link: {reason}; showing the window.");
        try { _form.BeginInvoke(new Action(ShowWindow)); } catch { }
    }

    public OfferResult OfferStaged(Version version, string dir)
    {
        var result = _updater.OfferManualStaged(version, dir);
        if (result is OfferResult.Started or OfferResult.Replaced)
            ShowWindow($"launched copy {Versions.Format(version)} staged; installing after the current file");
        return result;
    }

    // ------------------------------------------------------------------ data from a newer version

    /// <summary>Pause (for good), then update to at least that version if automatic install is on; otherwise, or if no
    /// such release exists, tell the user which version to install.</summary>
    private async void OnNewerData(Version newer)
    {
        if (Interlocked.Exchange(ref _newerDataHandled, 1) == 1) return;
        _engine.HoldForNewerData(newer);
        _updater.RequiredVersion = newer;
        string need = Versions.Format(newer);
        try
        {
            if (AutoInstallAllowed)
            {
                await _updater.CheckAsync(forceInstall: false);
                if (_updater.HandoffActive) return; // installing a release at least that new
            }
            else _updater.ShowNote($"automatic install is off; install version {need} or later (the data is from it)");
        }
        catch (Exception ex) { Log.Write("Newer-data update check failed: " + ex.Message); }
        string msg = $"Paused: your settings are from version {need}, newer than this one ({AppInfo.Version}). Install version {need} or later.";
        try { _form.BeginInvoke(new Action(() => _tray.ShowBalloonTip(10000, "Steam LZX Tray", msg, ToolTipIcon.Warning))); } catch { }
    }

    // ------------------------------------------------------------------

    private void ShowWindow()
    {
        if (!_form.Visible) _form.Show();
        if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
        _form.Activate();
        _form.BringToFront();
    }

    private void Animate()
    {
        var st = _engine.GetStatus();
        Icon next = st.Phase switch
        {
            Phase.Working => _icons.Spin[_frame = (_frame + 1) % _icons.Spin.Length],
            Phase.Waiting => _icons.Waiting,
            Phase.Paused => _icons.Paused,
            _ => _icons.Idle,
        };
        if (!ReferenceEquals(next, _currentIcon))
        {
            _tray.Icon = next;
            _currentIcon = next;
        }

        string tip = st.HaltNotice.Length > 0 ? "LZX: " + st.HaltNotice : st.Phase switch
        {
            Phase.Working => $"LZX: compressing {st.Game}",
            Phase.Waiting => $"LZX: waiting - {st.WaitReason}",
            Phase.Paused => "LZX: paused",
            _ => $"LZX: idle, saved {Fmt.Bytes(st.TotalBytesSaved)}",
        };
        if (tip.Length > 127) tip = tip.Substring(0, 124) + "...";
        if (tip != _lastTip)
        {
            _tray.Text = tip;
            _lastTip = tip;
        }
    }

    /// <summary>
    /// Exit (tray menu, uninstall, or the installer of an update): stop taking work, let Windows finish the current file
    /// (no timeout; the tray and Status page stay live and say so), then save and exit.
    /// </summary>
    private async void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            _engine.BeginStop();
            await _engine.WhenStoppedAsync();
        }
        catch (Exception ex) { Log.Write("Exit: waiting for the worker failed: " + ex.Message); }
        _anim.Stop();
        _tray.Visible = false;
        _engine.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionEnding -= OnSessionEnding;
            _showWait.Unregister(null);
            _updateWait.Unregister(null);
            _exitWait.Unregister(null);
            _link.Dispose();
            _updater.Dispose();
            _anim.Dispose();
            _tray.Dispose();
            _form.Dispose();
            _icons.Dispose();
        }
        base.Dispose(disposing);
    }
}
