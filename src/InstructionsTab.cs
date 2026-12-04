using System.Drawing;

namespace SteamLZXTray;

/// <summary>Read-only "Instructions" tab: short plain-language help for every setting and button.</summary>
internal static class InstructionsTab
{
    private static readonly (string Heading, string[] Lines)[] Sections =
    {
        ("What this app does", new[]
        {
            "It compresses your Steam games (and any custom folders you add) with Windows' built-in LZX compression, the same as \"compact /exe:lzx\".",
            "Games still run normally. They just take less disk space.",
            "It only works when the PC is idle enough, and it pauses itself whenever you need the PC.",
        }),
        ("How passes work", new[]
        {
            "A pass walks your libraries file by file and compresses anything that isn't compressed yet.",
            "A pass starts from the schedule, from a detected Steam update (if that box is ticked), or when you press Run Now.",
            "Once started, a pass keeps going until it's finished, even across restarts, reboots and power loss. It picks up where it left off.",
            "When a pass finishes, the app goes idle and waits for the next schedule time, Steam update or Run Now.",
            "Scheduled and update passes skip games already fully compressed at their current Steam build. A game Steam has updated gets compressed again.",
            "Total (Status tab) shows the files that are compressed right now and the space they save, measured from real file sizes per game. It is re-measured whenever a game is walked, and it counts 0 for checked (excluded) and uninstalled games. About once a week the daily pass is a full scan: it walks every file of every game, ignoring the finished-games record, to catch anything missed and recount the saved space.",
            "Files that are in use are skipped for now and retried later. Files that don't shrink go on the skip list and aren't tried again unless they change.",
            "Between every file it waits if: CPU is busy, the drive is busy, a game is in the foreground, or you paused it. After a wait, things must stay quiet for about 5 seconds before it continues.",
        }),
        ("Tray icon", new[]
        {
            "Spinning blue disc with a green arrow: compressing right now.",
            "Amber hourglass: a pass is running but waiting for the PC to be idle. Hover over the icon (or open the window) to see why.",
            "Grey with pause bars: paused by you.",
            "Still blue disc: idle, nothing to do until the next pass.",
            "Left-click the icon to open this window. Right-click for Open, Run Now, Pause/Resume and Exit.",
            "Closing this window only hides it to the tray. Use Exit in the tray menu to quit.",
        }),
        ("Settings (click \"Save settings\" to apply)", new[]
        {
            "Max CPU load (other processes): the app waits while other programs use more CPU than this percentage. Its own CPU use isn't counted. Default 50%.",
            "Max drive activity (other processes): the app waits while other programs read or write more than this many MB/s on the drive being compressed. Its own disk use isn't counted. Default 50 MB/s.",
            "Minimum file size: files smaller than this (in KB) are skipped. Default 4 KB.",
            "Schedule - Daily at: start a pass once a day at this time. If the PC was off at that time, one pass starts next time the app runs.",
            "Schedule - Every N hours: start a pass when this many hours have passed since the last scheduled pass.",
            "Schedule - Manual only: no scheduled passes. Passes start only from Run Now or a Steam update.",
            "Watch for Steam updates: when Steam finishes installing or updating a game, that game is queued and compressed at the next idle moment. At startup (and if the file watcher misses events), every game's install state is scanned so changes made while the app was off or unnoticed are still queued. During a long pass, live watching stays on and any game it detects is added to the queue; a full scan at the end of the pass also queues anything that changed or was installed. Untick to ignore Steam updates.",
            "Treat any fullscreen app in the foreground as a game: when ticked, any fullscreen window (a video player, for example) pauses work, not just games from your libraries.",
            "The Windows lock screen, sign-in and UAC screens, screensavers and the Windows shell (Start, search, desktop) never count as a game; while the PC is locked or a screensaver is running, the CPU and drive limits are ignored and work runs (still at lowest priority).",
            "Excluded drives: drive letters to never touch, separated by commas (for example X:, Y:). Libraries on those drives show as Skipped. Empty means no drives are excluded.",
            "Automatically install updates: checks GitHub about 2 minutes after startup and then every 6 hours. If a newer release exists, it downloads it and checks its SHA256; once the window is closed it pauses, waits for the current file to finish (no time limit) and then installs silently. While it waits, the window stays on Status and shows it. Untick to only be told an update is available. To update right now without waiting, run SteamLZXTray.exe --update from its install folder (it signals the running copy, which checks, verifies, pauses after the current file and installs, without waiting for the window to close).",
            "Start with Windows: starts the app in the tray when you sign in. This applies right away, no Save needed.",
            "Start Menu shortcut: keeps one \"Steam LZX Tray\" shortcut in the Start Menu. This applies right away, no Save needed.",
            "Custom folders (non-Steam): extra folders to compress, such as other game launchers' libraries. Add opens a folder picker. Remove deletes the selected folder from the list. Both save immediately.",
            "Custom folders are tracked per top-level subfolder. Unchanged subfolders are skipped on scheduled passes.",
        }),
        ("Exclusion list", new[]
        {
            "The Exclusion list tab shows currently installed Steam games (those with an ACF, a ready install, and a folder on disk) and any custom folders that still exist. Games that share one folder stay in step: ticking or unticking any of them does the same to the rest, and that folder is unpacked or compressed once. Each of those rows shows the same red or green state. There is no Save button: ticking or unticking a box applies immediately and is remembered.",
            "Only a click on the checkbox itself checks or unchecks a game; nothing in the list is selectable or highlighted, so clicking a name does nothing. A checked game is skipped by every kind of pass (scheduled, Steam-update, or Run Now) and is not counted in the Status totals. Checking it only sets a Pending flag (the row turns red). The decompress tracker then starts immediately, without waiting for the PC to be idle, at normal CPU and I/O priority, and checks or unpacks every file in the game (the skip list is ignored). It takes priority over compression: the current pass stops at the next file, saves its place, and resumes afterwards. An explicit Pause still pauses decompression. When the job finishes, the row turns green (Complete), and that game's skip-list entries are removed so a later recompress will recheck every file. Games that are already checked when the app starts (and are not Complete) start as Pending the same way, in the order they were checked.",
            "Unchecking a game clears its Pending and Complete flags (the row returns to the default look) and immediately queues the game for normal compression. It uses normal priority and the usual idle limits (no boost), joins the queue in order, and starts a pass for it right away if none is running. The queue is kept across restarts.",
            "Games that are no longer installed, and custom folders that no longer exist, are removed from the list and from saved exclusions when libraries are rescanned and at startup.",
            "Add folder... (at the bottom of the tab) adds a custom folder, the same as on the Settings tab.",
        }),
        ("Buttons", new[]
        {
            "Run Now: starts a full pass right away over everything, ignoring the record of finished games. Already compressed files and skip-listed files are still passed over quickly. It also un-pauses the app.",
            "Pause / Resume: stops work after the current file, or continues it. A running pass stays saved while paused.",
            "Rescan libraries: re-reads your Steam libraries and custom folders and refreshes the Status and Exclusion list tabs. Games that are no longer installed drop off the Exclusion list.",
            "Clear skip list: forgets the files that didn't compress, so they're tried again on the next pass.",
            "Reset game log: forgets which games and folders are finished, so the next scheduled pass checks everything again.",
            "Check for updates now: checks GitHub immediately. With automatic install on, a newer version installs straight away. With it off, you're asked first.",
            "Save settings: saves and applies the settings on the Settings tab.",
            "Uninstall...: removes the Start with Windows entry, the Start Menu shortcut and the program folder, then closes the app. It asks whether to keep your data (settings, logs, game log, skip list). Compressed files stay compressed and keep working.",
        }),
        ("Downloads", new[]
        {
            "SteamLZXTray.exe on the Releases page is a small native installer: it needs nothing but Windows, shows a status window, and closes itself when the handoff is done. It picks the lite or full app from the release (whether the .NET 8 Desktop Runtime is already on the PC), verifies it, and installs it. Use it if you are not sure which build you need. Older self-contained copies that look up SteamLZXTray.exe as their update also get this installer, which then puts the right app in place.",
            "SteamLZXTray-withframework.exe is self-contained: the .NET 8 runtime is bundled, so nothing else is needed. SteamLZXTray-noframework.exe is a smaller copy that uses the .NET 8 Desktop Runtime already on the PC (the Windows Desktop Runtime x64, from https://dot.net/v8). Automatic updates stay on the same kind of build you already have, and only use the installer if a newer release has no file for that kind. To switch, run the other kind of exe yourself (the same version or a newer one). An older copy is never installed over a newer one.",
        }),
        ("Good to know", new[]
        {
            "Steam updates and \"Verify integrity of game files\" write files back uncompressed. The next pass compresses them again.",
            "If a game's anti-cheat objects to compressed files, check it on the Exclusion list tab so it is skipped and decompressed.",
            "If a game's files report compression but none can be unpacked, the window title reads: Decompress stuck, reboot may fix.",
            "Created, accessed, and modified file dates are written back after a file is compressed or decompressed.",
            "When you install or update, the new exe asks the running app to save and exit, and waits with no time limit while Windows finishes the current file (it logs every 30 seconds). An automatic update is only started once the app has already paused after its current file. Only a copy that has used no CPU for 15 minutes (hung) is killed. If an update was interrupted (app killed, reboot), the next start finishes the update before any work resumes. Running a newer downloaded exe while the app runs hands it to the running app, which installs it the same way (after the current file); a same or older exe only brings up the window and never installs over a newer version, except that running the other kind of build (withframework vs. noframework) at the same version switches to that kind. If your settings come from a newer version than this one, the app pauses, saves nothing, and updates or tells you which version to install.",
            "Your data (settings, progress, logs) is kept in %LOCALAPPDATA%\\SteamLZXTray. The program is in %LOCALAPPDATA%\\Programs\\SteamLZXTray.",
        }),
    };

    public static TabPage Build()
    {
        var page = new TabPage("Instructions") { Padding = new Padding(6) };
        var box = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Window,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            DetectUrls = false,
            WordWrap = true,
            TabStop = false,
        };
        var baseFont = SystemFonts.MessageBoxFont ?? Control.DefaultFont;
        // Fonts live as long as the window (RichTextBox converts them to RTF formatting).
        var bodyFont = new Font(baseFont.FontFamily, 9.5f, FontStyle.Regular);
        var headFont = new Font(baseFont.FontFamily, 11f, FontStyle.Bold);

        foreach (var (heading, lines) in Sections)
        {
            box.SelectionFont = headFont;
            box.AppendText(heading + "\n");
            box.SelectionFont = bodyFont;
            box.SelectionBullet = true;
            box.SelectionIndent = 8;
            foreach (var line in lines) box.AppendText(line + "\n");
            box.SelectionBullet = false;
            box.SelectionIndent = 0;
            box.AppendText("\n");
        }
        box.SelectionStart = 0;
        box.ScrollToCaret();
        page.Controls.Add(box);
        return page;
    }
}
