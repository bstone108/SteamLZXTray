namespace SteamLZXTray;

internal static class Program
{
    private const string MutexName = @"Local\SteamLZXTray.SingleInstance.v1";
    private const string ShowEventName = @"Local\SteamLZXTray.ShowWindow.v1";
    private const string UpdateEventName = @"Local\SteamLZXTray.UpdateNow.v1";

    [STAThread]
    private static int Main(string[] args)
    {
        try { AppPaths.Ensure(); } catch { /* logging falls back silently */ }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("UI exception: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Fatal: " + e.ExceptionObject);
        ApplicationConfiguration.Initialize();

        // Anything not launched from the canonical install path is an installer/updater only
        // (there, --update means a silent install of this exe).
        bool updateFlag = args.Any(a => a.Equals("--update", StringComparison.OrdinalIgnoreCase));
        if (!Installer.IsRunningFromInstallPath)
            return Installer.RunInstall(silent: updateFlag);
        // From the install path, --update means: check GitHub now (no startup timer), download and verify the latest release,
        // then hand off without waiting for the window to close: pause after the current file, then start the installer.
        bool updateNow = updateFlag;

        string? postInstall = args.FirstOrDefault(a => a.StartsWith(Installer.PostInstallArg, StringComparison.OrdinalIgnoreCase))
            ?.Substring(Installer.PostInstallArg.Length);

        // Single instance. After an install/update handoff the old instance may still be exiting,
        // so wait for the mutex instead of bailing out.
        using var mutex = new Mutex(false, MutexName);
        bool owned;
        try { owned = mutex.WaitOne(postInstall != null ? 15000 : 0); }
        catch (AbandonedMutexException) { owned = true; } // previous instance was killed / lost power
        if (!owned)
        {
            // Another instance is running: ask it to update now (--update) or to show its window.
            try { using var ev = EventWaitHandle.OpenExisting(updateNow ? UpdateEventName : ShowEventName); ev.Set(); } catch { }
            return 0;
        }

        try
        {
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            using var updateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, UpdateEventName);
            using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.ExitEventName);
            Log.Write($"=== Steam LZX Tray {AppInfo.Version} starting from {Installer.CurrentExe} (args: {string.Join(' ', args)}) ===");

            bool freshInstall = AppSettings.IsFreshInstall();
            var settings = AppSettings.Load(Log.Write);
            Integration.ApplyAutoStart(settings, freshInstall);
            if (freshInstall) settings.Save();
            Integration.ApplyShortcutSetting(settings.StartMenuShortcut);

            using var ctx = new TrayContext(settings, showEvent, updateEvent, exitEvent, postInstall, updateNow);
            Application.Run(ctx);
            Log.Write("=== exiting ===");
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
        return 0;
    }
}
