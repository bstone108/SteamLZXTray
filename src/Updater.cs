using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace SteamLZXTray;

/// <summary>
/// Background auto-update from GitHub Releases (latest, non-draft, non-prerelease).
/// Downloads this build's flavor of the exe (SteamLZXTray.exe or SteamLZXTray-noframework.exe, falling back to the older SteamLZXTray-framework.exe name) plus SHA256SUMS.txt, verifies and stages them, then runs an <see cref="UpdateHandoff"/>:
/// wait for the window to close, pause after the current file, and only then launch the staged exe with --update
/// (installer mode), which stops this already-paused instance, replaces the exe and relaunches.
/// A handoff that was started but never finished (killed, reboot) is resumed at the next start before any work runs.
/// </summary>
internal sealed class Updater : IDisposable
{
    public const string LatestUrl = "https://api.github.com/repos/bstone108/SteamLZXTray/releases/latest";
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterFailedLaunch = TimeSpan.FromMinutes(30);
    /// <summary>Launches of one staged update before it is discarded (the next check downloads it again).</summary>
    private const int MaxLaunchAttempts = 3;
    /// <summary>In a staged update folder: the handoff was committed; holds the launch attempt count.</summary>
    public const string HandoffMarker = "handoff.pending";

    private readonly IUpdateHost _host;
    private readonly System.Threading.Timer _timer;
    private readonly System.Threading.Timer _retryTimer;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly object _lock = new();
    private string _lastResult = "not checked yet";
    private UpdateHandoff? _handoff; // guarded by _lock; one at a time

    public static string UpdatesDir => Path.Combine(AppPaths.Dir, "updates");

    /// <summary>Raised when a newer version is found but auto-install is off.</summary>
    public event Action<string>? UpdateAvailable;

    // No-internet handling: instead of reporting a failure, wait until the network has been up for 2 minutes, then retry.
    private static readonly TimeSpan NetworkStableFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _netChanged = new(false);
    private volatile bool _netAvailable = true;
    private int _waitingForNetwork; // 1 while the wait loop runs

    public Updater(IUpdateHost host)
    {
        _host = host;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _timer = new System.Threading.Timer(_ => _ = CheckAsync(forceInstall: false), null, FirstDelay, Interval);
        _retryTimer = new System.Threading.Timer(_ => RetryStaged(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>True from the start of a handoff until it fails or the app exits.</summary>
    public bool HandoffActive { get { lock (_lock) return _handoff != null; } }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        _netAvailable = e.IsAvailable;
        try { _netChanged.Set(); } catch { }
    }

    /// <summary>True when the exception means GitHub couldn't be reached at all (offline, DNS, connect failure, timeout).</summary>
    private static bool IsNoNetwork(Exception ex)
    {
        if (!NetworkInterface.GetIsNetworkAvailable()) return true;
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is HttpRequestException hre && hre.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
                return true;
            if (e is SocketException se && se.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData
                    or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostUnreachable or SocketError.HostDown
                    or SocketError.TimedOut or SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted)
                return true;
            if (e is TaskCanceledException or TimeoutException) return true; // HttpClient timeout
        }
        return false;
    }

    private void StartWaitingForNetwork()
    {
        SetProgress("waiting for network");
        if (Interlocked.Exchange(ref _waitingForNetwork, 1) == 1) return;
        Log.Write("Update check: no network; waiting until it has been up for 2 minutes.");
        _ = Task.Run(WaitForNetworkThenCheck);
    }

    private async Task WaitForNetworkThenCheck()
    {
        var token = _cts.Token;
        try
        {
            DateTime? upSince = null;
            while (!token.IsCancellationRequested)
            {
                bool up = _netAvailable && NetworkInterface.GetIsNetworkAvailable() && await ProbeGitHub(token);
                if (!up) upSince = null;
                else
                {
                    upSince ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - upSince.Value >= NetworkStableFor) break;
                }
                // Sleep until the next probe; a network change wakes us early (going down resets the 2-minute window).
                await Task.Run(() => WaitHandle.WaitAny(new[] { _netChanged, token.WaitHandle }, ProbeEvery), CancellationToken.None);
            }
        }
        catch (Exception ex) { Log.Write("Update check: network wait error: " + ex.Message); }
        finally { Interlocked.Exchange(ref _waitingForNetwork, 0); }

        if (token.IsCancellationRequested) return;
        Log.Write("Update check: network has been up for 2 minutes; retrying.");
        await CheckAsync(forceInstall: false);
    }

    /// <summary>Any HTTP response from api.github.com means the network path works.</summary>
    private static async Task<bool> ProbeGitHub(CancellationToken token)
    {
        try
        {
            using var http = NewClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://api.github.com/");
            using var resp = await http.SendAsync(req, token);
            return true;
        }
        catch { return false; }
    }

    public string LastResult { get { lock (_lock) return _lastResult; } }
    private void SetResult(string s) { lock (_lock) _lastResult = $"{DateTime.Now:g}: {s}"; Log.Write("Update check: " + s); }
    /// <summary>Handoff progress and other update notes: shown in the Update row and logged as "Update: ...".</summary>
    public void ShowNote(string s) { lock (_lock) _lastResult = $"{DateTime.Now:g}: {s}"; Log.Write("Update: " + s); }
    /// <summary>Transient progress shown live in Status (not logged).</summary>
    private void SetProgress(string s) { lock (_lock) _lastResult = s; }

    /// <summary>Running version as 4 numeric parts (test/dev builds that don't parse count as 0.0.0.0).</summary>
    public static Version RunningVersion => Versions.Parse(AppInfo.Version) ?? new Version(0, 0, 0, 0);

    /// <summary>
    /// Set when the data folder is from a newer version (<see cref="DataGuard"/>): only a release at least this new is
    /// installed, without waiting for the window to close (the app is paused anyway).
    /// </summary>
    public Version? RequiredVersion { get; set; }

    /// <summary>The version a handoff is pending for (active, or committed and waiting to retry), or null.</summary>
    public Version? PendingVersion
    {
        get
        {
            Version? active;
            lock (_lock) active = _handoff != null ? VersionOf(_handoff.Update) : null;
            var marked = HighestMarked()?.Version;
            return active == null ? marked : marked == null ? active : (active > marked ? active : marked);
        }
    }

    /// <summary>Flavor of the pending handoff, or null when none is pending.</summary>
    public AppFlavor? PendingFlavor
    {
        get
        {
            StagedUpdate? staged = null;
            lock (_lock) if (_handoff != null) staged = _handoff.Update;
            staged ??= HighestMarked() is { } m ? new StagedUpdate("v" + Versions.Format(m.Version), m.Dir) : null;
            return staged != null ? FlavorOf(staged) : null;
        }
    }

    /// <summary>
    /// Check GitHub. Returns the newer tag if one exists. Installs when auto-install is on or forceInstall.
    /// </summary>
    public async Task<string?> CheckAsync(bool forceInstall)
    {
        lock (_lock)
        {
            if (_handoff is { Committed: true } committed) return committed.Update.Tag; // already launching; a check can't change it
            if (_handoff != null && forceInstall)
            {
                // --update / Install now while a handoff waits for the window: stop waiting for it. (The check below can
                // still replace the pending version with a higher release.)
                _handoff.SkipWindowWait();
                Log.Write($"Update {_handoff.Update.Tag}: install now requested; not waiting for the window to close.");
            }
        }
        if (!await _busy.WaitAsync(0)) return null;
        try
        {
            SetProgress("checking GitHub...");
            using var http = NewClient();
            using var resp = await http.GetAsync(LatestUrl);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) { SetResult("no published release yet"); return null; }
            if (!resp.IsSuccessStatusCode) { SetResult($"GitHub API returned {(int)resp.StatusCode} {resp.ReasonPhrase}"); return null; }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if ((root.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True) ||
                (root.TryGetProperty("prerelease", out var pr) && pr.ValueKind == JsonValueKind.True))
            { SetResult("latest release is a draft/prerelease; ignored"); return null; }

            string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var remote = Versions.Parse(tag);
            var local = RunningVersion;
            if (remote == null) { SetResult($"latest tag '{tag}' is not a 4-part version; ignored"); return null; }
            if (remote <= local) { SetResult($"up to date ({AppInfo.Version}; latest {tag})"); CleanupLeftovers(); return null; }
            if (RequiredVersion is Version need && remote < need)
            { SetResult($"latest release {tag} is older than {Versions.Format(need)}, which the data needs; not installing"); return null; }

            string? exeName = null, exeUrl = null, sumsUrl = null;
            var assetNames = new List<string>();
            var assetUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                    string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    assetNames.Add(name);
                    assetUrls[name] = url;
                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = url;
                }
            exeName = Flavors.PickReleaseExe(AppInfo.Flavor, assetNames);
            if (exeName == null || !assetUrls.TryGetValue(exeName, out exeUrl) || string.IsNullOrEmpty(exeUrl) || sumsUrl == null)
            {
                string wanted = string.Join(" or ", Flavors.ReleaseExeNames(AppInfo.Flavor));
                SetResult($"{tag} is newer but its {wanted} / SHA256SUMS assets are incomplete; skipped");
                return null;
            }

            if (!(_host.AutoInstallAllowed || forceInstall))
            {
                SetResult($"update available: {tag} (automatic install is off)");
                UpdateAvailable?.Invoke(tag);
                return tag;
            }

            var staged = await DownloadAndVerify(http, tag, exeName, exeUrl, sumsUrl);
            if (staged != null) OfferHandoff(staged, skipWindowWait: forceInstall || RequiredVersion != null);
            return tag;
        }
        catch (Exception ex) when (IsNoNetwork(ex))
        {
            StartWaitingForNetwork(); // not a failure: retry once the network has been up for 2 minutes
            return null;
        }
        catch (Exception ex)
        {
            SetResult("failed: " + ex.Message);
            Log.Write("Update check exception: " + ex);
            return null;
        }
        finally { _busy.Release(); }
    }

    /// <summary>Download (or reuse a previously staged copy) and verify. Null if verification failed.</summary>
    private async Task<StagedUpdate?> DownloadAndVerify(HttpClient http, string tag, string exeName, string exeUrl, string sumsUrl)
    {
        var staged = new StagedUpdate(tag, Path.Combine(UpdatesDir, tag.TrimStart('v', 'V')));
        Directory.CreateDirectory(staged.Dir);

        // Reuse a previously staged, already-verified copy when it still matches the local SHA256SUMS.
        if (TryVerifyStaged(staged.Exe, staged.Sums, out _, out _)) return staged;

        Log.Write($"Downloading update {tag} ({exeName}) to {staged.Dir}");
        SetProgress($"downloading {tag}...");
        await Download(http, sumsUrl, staged.Sums);
        await Download(http, exeUrl, staged.Exe);
        SetProgress($"verifying {tag}...");
        string? expected = Flavors.HashOf(File.ReadAllText(staged.Sums), exeName);
        string actual = Sha256File(staged.Exe);
        if (expected != null && expected == actual)
        {
            // Stage as SteamLZXTray.exe so the installer and later re-verify don't care which asset name was downloaded.
            File.WriteAllText(staged.Sums, Flavors.LocalSums(actual));
            return staged;
        }

        Discard(staged);
        SetResult($"{tag} download FAILED verification (expected {expected ?? "none"} for {exeName}, got {actual}); deleted, not installed");
        return null;
    }

    /// <summary>
    /// At startup, before the engine starts: a staged update whose handoff was committed but never completed (killed,
    /// reboot, failed install). Re-verified; a bad copy or one that already failed <see cref="MaxLaunchAttempts"/> times is
    /// discarded (null, normal start). The caller holds the engine and calls <see cref="ResumeHandoff"/>.
    /// </summary>
    public static StagedUpdate? FindUnfinishedHandoff()
    {
        try
        {
            if (HighestMarked() is not { } newest) return null;

            var staged = new StagedUpdate("v" + Path.GetFileName(newest.Dir), newest.Dir);
            int attempts = ReadAttempts(staged);
            if (attempts >= MaxLaunchAttempts)
            {
                Log.Write($"Update {staged.Tag}: the handoff was attempted {attempts} time(s) without completing; discarding the staged copy (the next check downloads it again).");
                Discard(staged);
                return null;
            }
            if (!TryVerifyStaged(staged.Exe, staged.Sums, out var actual, out var expected))
            {
                Log.Write($"Update {staged.Tag}: unfinished handoff found, but the staged copy failed verification (expected {expected ?? "none"}, got {actual}); discarded, starting normally.");
                Discard(staged);
                return null;
            }
            Log.Write($"Update {staged.Tag}: a handoff was started but never finished (attempt {attempts} of {MaxLaunchAttempts} so far); handing off before any work resumes.");
            return staged;
        }
        catch (Exception ex)
        {
            Log.Write("Update: checking for an unfinished handoff failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Resume an unfinished handoff found at startup (no wait for the window; it is closed at startup anyway).</summary>
    public void ResumeHandoff(StagedUpdate staged) => OfferHandoff(staged, skipWindowWait: true);

    /// <summary>
    /// A copy of a newer version, launched by hand, staged itself and asks to be installed (<see cref="InstanceLink"/>).
    /// It goes through the same handoff as a downloaded update, without waiting for the window to close (a deliberate launch,
    /// like --update): pause, wait for the current file, re-verify, hand off.
    /// </summary>
    public OfferResult OfferManualStaged(Version version, string dir)
    {
        var staged = new StagedUpdate("v" + Versions.Format(version), Path.Combine(UpdatesDir, Versions.Format(version)));
        if (!Installer.SamePath(dir, staged.Dir)) { Log.Write($"Manual launch: refused staged copy outside the updates folder: {dir}"); return OfferResult.Invalid; }
        if (!TryVerifyStaged(staged.Exe, staged.Sums, out var actual, out var expected))
        {
            Log.Write($"Manual launch: staged {staged.Tag} failed verification (expected {expected ?? "none"}, got {actual}); refused.");
            return OfferResult.Invalid;
        }
        if (Installer.ExeVersion(staged.Exe) != version)
        {
            Log.Write($"Manual launch: staged exe is not version {staged.Tag}; refused.");
            return OfferResult.Invalid;
        }
        // Same version, other flavor: a deliberate switch, allowed. Older, or same version and same flavor: refuse.
        if (!Flavors.Prefer(version, FlavorOf(staged), RunningVersion, AppInfo.Flavor)) return OfferResult.AlreadyNewer;
        var result = OfferHandoff(staged, skipWindowWait: true);
        Log.Write($"Manual launch: {staged.Tag} offered by a launched copy: {result}.");
        return result;
    }

    /// <summary>
    /// Start a handoff for a staged update, or switch a pending one to it when it is higher (or the same version and the
    /// other flavor). Only the preferred offer is kept; a worse offer changes nothing (except that skipWindowWait still
    /// applies), and an offer that arrives once a launch is committed gets <see cref="OfferResult.Busy"/>.
    /// </summary>
    private OfferResult OfferHandoff(StagedUpdate staged, bool skipWindowWait)
    {
        var version = VersionOf(staged);
        var flavor = FlavorOf(staged);
        UpdateHandoff handoff;
        StagedUpdate? superseded = null;
        lock (_lock)
        {
            if (_handoff != null)
            {
                var current = _handoff.Update;
                if (!Flavors.Prefer(version, flavor, VersionOf(current), FlavorOf(current)))
                {
                    if (skipWindowWait) _handoff.SkipWindowWait();
                    return OfferResult.AlreadyNewer;
                }
                if (!_handoff.TryReplace(staged, skipWindowWait)) return OfferResult.Busy;
                superseded = current;
                handoff = _handoff;
            }
            else
            {
                if (HighestMarked() is { } marked && !Flavors.Prefer(version, flavor, marked.Version, Installer.ExeFlavor(Path.Combine(marked.Dir, "SteamLZXTray.exe"))))
                    return OfferResult.AlreadyNewer; // waiting to retry a better offer
                handoff = _handoff = new UpdateHandoff(staged, _host, Verify, Launch, ShowNote);
                if (skipWindowWait) handoff.SkipWindowWait();
            }
        }
        // Committed: if this process ends before the handoff completes, the next start resumes it before working.
        if (!File.Exists(Path.Combine(staged.Dir, HandoffMarker))) WriteAttempts(staged, 0);
        ClearOtherMarkers(staged);
        if (superseded != null)
        {
            Log.Write($"Update: the pending handoff now installs the higher {staged.Tag} instead of {superseded.Tag}.");
            return OfferResult.Replaced;
        }
        _ = Task.Run(() => RunHandoff(handoff));
        return OfferResult.Started;
    }

    private static Version VersionOf(StagedUpdate s) => Versions.Parse(s.Tag) ?? new Version(0, 0, 0, 0);
    private static AppFlavor FlavorOf(StagedUpdate s) => Installer.ExeFlavor(s.Exe);

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>The highest staged update with a committed handoff (newer than this version), or null.</summary>
    private static (string Dir, Version Version)? HighestMarked()
    {
        try
        {
            if (!Directory.Exists(UpdatesDir)) return null;
            var best = Directory.GetDirectories(UpdatesDir)
                .Select(d => (Dir: d, Version: Versions.Parse(Path.GetFileName(d))))
                .Where(x => x.Version != null && File.Exists(Path.Combine(x.Dir, HandoffMarker))
                            && Flavors.Prefer(x.Version!, Installer.ExeFlavor(Path.Combine(x.Dir, "SteamLZXTray.exe")), RunningVersion, AppInfo.Flavor))
                .OrderByDescending(x => x.Version)
                .FirstOrDefault();
            return best.Dir == null ? null : (best.Dir, best.Version!);
        }
        catch { return null; }
    }

    /// <summary>Only one committed handoff: drop the marker of any other staged version.</summary>
    private static void ClearOtherMarkers(StagedUpdate keep)
    {
        try
        {
            foreach (var d in Directory.GetDirectories(UpdatesDir))
                if (!Installer.SamePath(d, keep.Dir)) TryDelete(Path.Combine(d, HandoffMarker));
        }
        catch { }
    }

    private async Task RunHandoff(UpdateHandoff handoff)
    {
        HandoffOutcome outcome;
        try { outcome = await handoff.RunAsync(_cts.Token); }
        catch (OperationCanceledException) { return; } // app exiting; the marker resumes the handoff next start
        catch (Exception ex)
        {
            Log.Write($"Update {handoff.Update.Tag}: handoff error: {ex}");
            try { _host.EndHold("update handoff error"); } catch { }
            outcome = HandoffOutcome.LaunchFailed;
        }

        var staged = handoff.Update; // the version it ended with (a higher one may have replaced the first)
        switch (outcome)
        {
            case HandoffOutcome.Abandoned:
                TryDelete(Path.Combine(staged.Dir, HandoffMarker));
                break;
            case HandoffOutcome.VerifyFailed:
                Discard(staged);
                break;
            case HandoffOutcome.LaunchFailed:
                if (ReadAttempts(staged) >= MaxLaunchAttempts)
                {
                    Discard(staged);
                    ShowNote($"{staged.Tag}: handoff failed {MaxLaunchAttempts} times; discarded (the next check downloads it again)");
                }
                else
                {
                    ShowNote($"{staged.Tag}: handoff failed; work resumed, retrying in {RetryAfterFailedLaunch.TotalMinutes:0} min");
                    _retryTimer.Change(RetryAfterFailedLaunch, Timeout.InfiniteTimeSpan);
                }
                break;
        }
        lock (_lock) if (ReferenceEquals(_handoff, handoff)) _handoff = null;
    }

    /// <summary>Retry after a failed launch: same staged copy, same order (window closed, pause, verify, launch).</summary>
    private void RetryStaged()
    {
        try
        {
            if (HandoffActive) return;
            var staged = FindUnfinishedHandoff();
            if (staged != null) OfferHandoff(staged, skipWindowWait: false);
        }
        catch (Exception ex) { Log.Write("Update retry failed: " + ex.Message); }
    }

    private static bool Verify(StagedUpdate s) => TryVerifyStaged(s.Exe, s.Sums, out _, out _);

    /// <summary>Starts the staged exe in installer mode. Returns a task that completes when it exits, or null if it didn't start.</summary>
    private Task? Launch(StagedUpdate s)
    {
        try
        {
            WriteAttempts(s, ReadAttempts(s) + 1);
            var psi = new ProcessStartInfo(s.Exe) { UseShellExecute = false, WorkingDirectory = s.Dir };
            psi.ArgumentList.Add("--update");
            var p = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
            Log.Write($"Update {s.Tag}: installer started (pid {p.Id}); it stops this paused instance and installs.");
            return p.WaitForExitAsync().ContinueWith(_ => p.Dispose(), TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Write($"Update {s.Tag}: the installer could not be started: {ex.Message}");
            return null;
        }
    }

    private static int ReadAttempts(StagedUpdate s)
    {
        try { return int.TryParse(File.ReadAllText(Path.Combine(s.Dir, HandoffMarker)).Trim(), out int n) ? n : 0; }
        catch { return 0; }
    }

    private static void WriteAttempts(StagedUpdate s, int attempts)
    {
        try { File.WriteAllText(Path.Combine(s.Dir, HandoffMarker), attempts.ToString()); }
        catch (Exception ex) { Log.Write($"Update {s.Tag}: could not write the handoff marker: {ex.Message}"); }
    }

    private static void Discard(StagedUpdate s)
    {
        try { if (Directory.Exists(s.Dir)) Directory.Delete(s.Dir, true); }
        catch (Exception ex) { Log.Write($"Could not delete staged update {s.Dir}: {ex.Message}"); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>True if exe + SHA256SUMS.txt are present and the hash matches.</summary>
    private static bool TryVerifyStaged(string exe, string sums, out string actual, out string? expected)
    {
        actual = "";
        expected = null;
        if (!File.Exists(exe) || !File.Exists(sums)) return false;
        foreach (var line in File.ReadAllLines(sums))
        {
            var parts = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*').Trim().Equals("SteamLZXTray.exe", StringComparison.OrdinalIgnoreCase))
                expected = parts[0].Trim().ToLowerInvariant();
        }
        using (var fs = File.OpenRead(exe)) actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        return expected != null && expected.Length == 64 && actual == expected;
    }

    private static async Task Download(HttpClient http, string url, string path)
    {
        string tmp = path + ".part";
        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
            await src.CopyToAsync(dst);
            await dst.FlushAsync();
        }
        File.Move(tmp, path, true);
    }

    private static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SteamLZXTray", Sanitize(AppInfo.Version)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    private static string Sanitize(string v)
    {
        var s = new string(v.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-').ToArray());
        return s.Length > 0 ? s : "dev";
    }


    /// <summary>Remove old binaries and staged copies (see <see cref="LeftoverCleanup"/>). True if something was still in use.</summary>
    public static bool CleanupLeftovers() => LeftoverCleanup.RunForApp(Installer.InstallDir, UpdatesDir, RunningVersion, AppInfo.Flavor).InUse > 0;

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        try { _cts.Cancel(); } catch { }
        _timer.Dispose();
        _retryTimer.Dispose();
        // _busy is deliberately not disposed: a check still in flight releases it in its finally block, and
        // releasing a disposed SemaphoreSlim throws. It holds no OS handle unless AvailableWaitHandle is used.
    }
}
