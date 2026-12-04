using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace SteamLZXTray;

/// <summary>Answer to a staged-update offer.</summary>
internal enum OfferResult
{
    /// <summary>A handoff for it started (pause, current file, handoff).</summary>
    Started,
    /// <summary>A pending handoff for a lower version now installs this one instead.</summary>
    Replaced,
    /// <summary>The running copy, or the update it is already handing off to, is this version or newer.</summary>
    AlreadyNewer,
    /// <summary>A handoff is already launching (or just ended); ask again shortly.</summary>
    Busy,
    /// <summary>Not in the updates folder, failed verification, or not the version it claims.</summary>
    Invalid,
}

/// <summary>What the running copy answers on the link (the tray context implements it).</summary>
internal interface IInstanceLinkHost
{
    Version Running { get; }
    AppFlavor RunningFlavor { get; }
    /// <summary>Version of a pending update handoff, or null.</summary>
    Version? Pending { get; }
    /// <summary>Flavor of the pending update, or null when none is pending.</summary>
    AppFlavor? PendingFlavor { get; }
    void ShowWindow(string reason);
    OfferResult OfferStaged(Version version, string dir);
}

/// <summary>
/// The single-instance link: besides the named Show/Update/Exit events, the running copy serves a per-user, per-session
/// named pipe (current user only) so another copy can exchange versions with it. One text request line, one reply line:
/// <code>
/// HELLO &lt;version&gt;            -> VERSION &lt;running&gt; &lt;pending or -&gt; &lt;pid&gt; [&lt;runningFlavor&gt; [&lt;pendingFlavor or -&gt;]]
/// SHOW &lt;reason&gt;              -> OK
/// STAGED &lt;version&gt; &lt;dir&gt;     -> Started | Replaced | AlreadyNewer | Busy | Invalid   (an OfferResult)
/// </code>
/// Flavor fields were added in 2026.12.03.01; older replies have only four tokens and are treated as self-contained.
/// Builds up to 2026.11.28.17 have no pipe; a launched copy then falls back to the events. The STAGED line is unchanged
/// so a newer copy can still hand a higher-version exe to a 2026.11.28.18–.20 running copy (flavor is read from the staged exe).
/// </summary>
internal static class InstanceLink
{
    public const string ShowEventName = @"Local\SteamLZXTray.ShowWindow.v1";
    public const string UpdateEventName = @"Local\SteamLZXTray.UpdateNow.v1";

    public static string PipeName
    {
        get
        {
            string user = new(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
            return $"SteamLZXTray.Link.v1.{user}.{Process.GetCurrentProcess().SessionId}";
        }
    }

    /// <summary>Reply of the running copy to HELLO. Flavors default to self-contained when the running copy is older and omits them.</summary>
    public sealed record Hello(Version Running, Version? Pending, int Pid, AppFlavor RunningFlavor = AppFlavor.SelfContained, AppFlavor? PendingFlavor = null);

    // ------------------------------------------------------------------ protocol (pure)

    public static string Handle(string? request, IInstanceLinkHost host)
    {
        var (verb, rest) = Split(request);
        switch (verb)
        {
            case "HELLO":
                string pending = host.Pending is Version p ? Versions.Format(p) : "-";
                string pendingFlavor = host.Pending is Version ? Flavors.Format(host.PendingFlavor ?? AppFlavor.SelfContained) : "-";
                return $"VERSION {Versions.Format(host.Running)} {pending} {Environment.ProcessId} {Flavors.Format(host.RunningFlavor)} {pendingFlavor}";
            case "SHOW":
                host.ShowWindow(rest);
                return "OK";
            case "STAGED":
                var (ver, dir) = Split(rest);
                return Versions.Parse(ver) is Version v && dir.Length > 0 ? host.OfferStaged(v, dir).ToString() : nameof(OfferResult.Invalid);
            default:
                return "ERROR unknown request";
        }
    }

    public static Hello? ParseHello(string? reply)
    {
        var parts = (reply ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || parts[0] != "VERSION" || Versions.Parse(parts[1]) is not Version running) return null;
        var pending = Versions.Parse(parts[2]);
        int pid = int.TryParse(parts[3], out int n) ? n : 0;
        // 2026.11.28.18–.20 replied with four tokens only; those builds were all self-contained.
        var runningFlavor = parts.Length >= 5 ? Flavors.Parse(parts[4]) : AppFlavor.SelfContained;
        AppFlavor? pendingFlavor = parts.Length >= 6 && parts[5] != "-" ? Flavors.Parse(parts[5])
            : pending != null ? AppFlavor.SelfContained : null;
        return new Hello(running, pending, pid, runningFlavor, pendingFlavor);
    }

    public static OfferResult ParseOffer(string? reply) =>
        Enum.TryParse<OfferResult>(reply?.Trim(), out var r) ? r : OfferResult.Invalid;

    private static (string Verb, string Args) Split(string? line)
    {
        line = (line ?? "").Trim();
        int i = line.IndexOf(' ');
        return i < 0 ? (line.ToUpperInvariant(), "") : (line[..i].ToUpperInvariant(), line[(i + 1)..].Trim());
    }

    // ------------------------------------------------------------------ client

    /// <summary>One request, one reply. Null when no running copy serves the link (none running, or an older build).</summary>
    public static string? Request(string pipeName, string request, TimeSpan connectTimeout)
    {
        var until = DateTime.UtcNow + connectTimeout;
        while (true)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            try
            {
                var left = until - DateTime.UtcNow;
                pipe.Connect((int)Math.Max(1, left.TotalMilliseconds));
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                // The server re-opens the pipe between requests: retry briefly instead of reporting "no running copy".
                if (DateTime.UtcNow >= until) return null;
                Thread.Sleep(100);
                continue;
            }
            catch (UnauthorizedAccessException) { return null; }

            try
            {
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                writer.WriteLine(request);
                var read = reader.ReadLineAsync();
                return read.Wait(TimeSpan.FromSeconds(30)) ? read.Result : null;
            }
            catch (Exception ex) when (ex is IOException or AggregateException) { return null; }
        }
    }

    public static Hello? SayHello(string pipeName, Version mine, TimeSpan connectTimeout) =>
        ParseHello(Request(pipeName, "HELLO " + Versions.Format(mine), connectTimeout));
}

/// <summary>The running copy's end of the link: one connection at a time, each answered by <see cref="InstanceLink.Handle"/>.</summary>
internal sealed class InstanceLinkServer : IDisposable
{
    private readonly string _pipeName;
    private readonly IInstanceLinkHost _host;
    private readonly CancellationTokenSource _cts = new();

    public InstanceLinkServer(string pipeName, IInstanceLinkHost host)
    {
        _pipeName = pipeName;
        _host = host;
        _ = Task.Run(ServeAsync);
    }

    private NamedPipeServerStream NewPipe() => new(_pipeName, PipeDirection.InOut, MaxListeners, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Two instances: the next one listens before the current request is answered, so no client finds a gap.</summary>
    private const int MaxListeners = 2;

    private async Task ServeAsync()
    {
        var ct = _cts.Token;
        NamedPipeServerStream? next = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                next ??= NewPipe();
                var pipe = next;
                await pipe.WaitForConnectionAsync(ct);
                next = NewPipe();
                await AnswerAndCloseAsync(pipe, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                if (ex is not (OperationCanceledException or IOException)) Log.Write("Instance link error: " + ex.Message);
                try { next?.Dispose(); } catch { }
                next = null;
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
        try { next?.Dispose(); } catch { }
    }

    /// <summary>A client that hangs up or breaks its pipe ends only its own connection, never the listener queued behind it.</summary>
    private async Task AnswerAndCloseAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try { await AnswerAsync(pipe, ct); }
        catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { }
        finally { try { pipe.Dispose(); } catch { } }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30)); // a stuck client can't block the link
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        string? request = await reader.ReadLineAsync(timeout.Token);
        string reply;
        try { reply = InstanceLink.Handle(request, _host); }
        catch (Exception ex) { reply = "ERROR " + ex.Message; Log.Write("Instance link: request failed: " + ex); }
        await writer.WriteLineAsync(reply.AsMemory(), timeout.Token);
        await reader.ReadLineAsync(timeout.Token); // wait for the client to close, so the reply is never cut off
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
    }
}
