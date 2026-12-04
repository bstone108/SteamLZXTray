# Steam LZX Tray

Steam LZX Tray sits in the Windows tray and compresses your Steam library in the background. It uses Windows' own LZX compression (the same kind as `compact /c /exe:lzx`), so games still run and just take less disk space. You can add other folders too.

You don't have to set anything up. The first time you run it, it installs itself, starts in the tray, and starts compressing your Steam library right away. You don't have to do anything else. It only works while the PC is idle enough, and it pauses itself when you are using the PC. Click the tray icon if you want the extra settings. You can leave them as they are.

## Download and install

Get the latest build from [Releases](https://github.com/bstone108/SteamLZXTray/releases/latest). It runs on 64-bit Windows 10 or 11. Windows may warn you the first time, because the file is not signed. Choose **More info**, then **Run anyway**.

You can run any of the three files. Each one installs the app.

- **SteamLZXTray-withframework.exe** includes .NET. It works on any PC. The file is bigger.
- **SteamLZXTray-noframework.exe** is smaller. It needs the .NET 8 Desktop Runtime already installed.
- **SteamLZXTray.exe** is just an installer. It checks your PC and downloads the right copy. It needs an internet connection.

If you don't know whether you have .NET installed, download **SteamLZXTray.exe**. It will figure it out.

The first run puts the app in `%LOCALAPPDATA%\Programs\SteamLZXTray`, adds a Start menu shortcut, turns on Start with Windows, and opens it in the tray.

## Day to day

The app lives in the system tray.

- Left-click the icon to open the window. Closing the window hides it again. Right-click for **Open**, **Run Now**, **Pause** or **Resume**, and **Exit**.
- The icon spins while it is compressing, shows an hourglass while it is waiting for the PC to be idle, and turns grey when you pause it. Hover the icon for a short status.
- The **Status** page shows what it is doing: the library, game, and file, how much space is saved, and the last update check.
- **Pause** stops after the current file. **Resume** continues. **Run Now** walks the library again, including games it already finished.
- It waits when the PC is busy: high CPU, a busy drive, or a game or fullscreen app in front. A daily pass runs at 3:00 by default. If the PC was off then, it catches up the next time it starts. **Watch for Steam updates** is on, so a game Steam just installed or updated is compressed again.

Settings you might change are on the **Settings** tab. Click **Save settings** for most of them. **Start with Windows** and the **Start Menu shortcut** apply as soon as you tick them.

- Schedule: daily at a time, every few hours, or manual only.
- **Watch for Steam updates**.
- **Excluded drives**: drive letters to leave alone.
- **Custom folders**: other folders to compress the same way. **Add** and **Remove** save right away.
- How busy the PC can be before it waits, and the smallest file it will compress.

## Exclusion list

Click the tray icon and open the **Exclusion list** tab. It lists your installed Steam games, and any custom folders you added. Tick the checkbox itself. Clicking the name does nothing. The change is saved right away.

Tick a game or folder to unpack it and stop compressing it from then on. Unpacking starts immediately, even if the PC is busy, and it goes ahead of other compression. The row is red while that runs and green when it is done. **Pause** still pauses it. You do not need to verify the game in Steam.

Untick it to compress it again. That follows the usual idle rules. If the app is not already busy with a pass, it starts right away.

The list is remembered. Unpacking that was not finished continues the next time the app starts. If unpacking gets stuck, the window title says a reboot may fix it. Games you uninstall in Steam, and custom folders that are gone, drop off the list.

## Updates

Updates install themselves. **Automatically install updates** is on. About two minutes after startup, and then every six hours, it looks for a newer release, checks the download, and installs it after the current file finishes. **Check for updates now** is on the Settings tab. If automatic install is off, it asks before installing.

It stays on the kind of build you already have (with .NET included, or using the runtime already on the PC). To switch, run the other download.

## Uninstall

**Settings → Uninstall...** removes the Start with Windows entry, the Start menu shortcut, and the program folder, then closes the app. It asks whether to keep your settings and logs. Files that are already compressed stay compressed and keep working.

To unpack a game and keep the app, use the Exclusion list.

## Files and folders

The program is `%LOCALAPPDATA%\Programs\SteamLZXTray\SteamLZXTray.exe`.

Your data stays in `%LOCALAPPDATA%\SteamLZXTray\` and is kept when the app updates:

| File | What it is for |
|---|---|
| `settings.json` (and `.bak`) | Your settings, including excluded games, custom folders, and whether the Start Menu shortcut is on. |
| `state.json` (and `.bak`) | Where a pass stopped, this run's stats, queued Steam updates, Exclusion list pending and complete flags, the snapshot of games at the start of the pass, the last known Steam install state, space saved per game, the last full-scan date, and the data baseline. |
| `gamelog.json` (and `.bak`) | Games already compressed (library path and app id, with the Steam build id) and a signature for each custom folder (newest file time and file count). |
| `skiplist` | Files that did not shrink, or that failed. Each line is `size\|mtime\|reason\|path`. A file is left alone until its size or modified time changes. |
| `logs\SteamLZXTray.log` | The log. It rotates at 2 MB and keeps 5 older files. |
| `updates\<version>\` | Update downloads that have been checked. Older copies are removed. |

## Things to know

- Steam updates and **Verify integrity of game files** write files back uncompressed. With **Watch for Steam updates** on (the default), or on the next scheduled pass, they are compressed again.
- Soundtracks, Workshop items and Source mods are compressed with the game they belong to. Games that share one folder are compressed once, and ticking any of them on the Exclusion list ticks the rest and unpacks that folder once. Download folders and the shader cache are left alone.
- Some anti-cheat games may object to compressed program files. Tick those games on the Exclusion list. They are skipped and unpacked. You do not have to verify them in Steam.
- DirectStorage games are not detected or left out. Compression still works, but the game uses more CPU when it loads.
- A very large file is compressed in one step. The app only checks whether the PC is idle between files, not in the middle of a file.
- The "drive busy" pause is an estimate of other programs' disk use on that drive. It leaves out this app and the Windows system process, which is where the compression writes show up. Disk use on another drive, or reads served from cache, can make that number a little off.
- **Excluded drives** is empty by default, so every compatible drive is included. Add drive letters in Settings to leave a drive alone.
- The installer matches the full path and ignores letter case. Starting it through an old 8.3 short name, or through a linked folder, looks like a different place, so it installs again.
- A very old test build (0.1.0-test) does not notice the installer's request to quit. If one is still running, exit it from its tray menu. The installer will ask.

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The project builds on Windows or Linux.

```
dotnet publish src/SteamLZXTray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:AppFlavor=withframework -o publish
```

That writes the self-contained app to `publish/SteamLZXTray.exe`. For the smaller build, which needs the .NET 8 Desktop Runtime to run:

```
dotnet publish src/SteamLZXTray.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:AppFlavor=noframework -o publish-noframework
```

## License

MIT. See [LICENSE](LICENSE).
