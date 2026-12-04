using System.Net;
using System.Net.Http.Headers;

namespace SteamLZXTray;

/// <summary>
/// Update downloads that survive slow and flaky links. The file is written to a .part named after the asset; a
/// resumable download continues a leftover .part with a Range request, so progress is kept across attempts and checks.
/// There is no total time limit, only a limit on silence: a connection that delivers nothing for <c>stallTimeout</c> is
/// retried, and only <c>maxStalledAttempts</c> attempts in a row without progress give up (the .part stays for the next
/// try). HTTP error statuses are thrown at once as <see cref="HttpRequestException"/> with a StatusCode.
/// </summary>
internal static class ResumableDownload
{
    /// <summary>Returns true if it continued an earlier .part (the caller re-downloads once if such a file doesn't verify).</summary>
    public static async Task<bool> ToFileAsync(HttpClient http, string url, string path, string partName, bool resumable,
        TimeSpan stallTimeout, int maxStalledAttempts, Func<int, TimeSpan>? backoff = null, CancellationToken ct = default)
    {
        backoff ??= stalled => TimeSpan.FromSeconds(Math.Min(30, 2 * stalled + 1));
        string part = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, partName + ".part");
        if (!resumable) TryDelete(part);
        bool resumed = false;
        for (int stalled = 0; ; )
        {
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
            watchdog.CancelAfter(stallTimeout);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, watchdog.Token);
                if (have > 0 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { TryDelete(part); continue; }
                resp.EnsureSuccessStatusCode();
                bool append = have > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                resumed |= append;
                await using (var src = await resp.Content.ReadAsStreamAsync(watchdog.Token))
                await using (var dst = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[81920];
                    int n;
                    while ((n = await src.ReadAsync(buf, watchdog.Token)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        watchdog.CancelAfter(stallTimeout); // the limit is on silence, not on total time
                    }
                }
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is OperationCanceledException or IOException
                || (ex is HttpRequestException hre && hre.StatusCode == null)))
            {
                long now = File.Exists(part) ? new FileInfo(part).Length : 0;
                stalled = now > have ? 0 : stalled + 1;
                if (stalled >= maxStalledAttempts)
                {
                    if (ex is OperationCanceledException)
                        throw new TimeoutException($"download stalled with {now} bytes so far; it resumes at the next try", ex);
                    throw;
                }
                await Task.Delay(backoff(stalled), ct);
            }
        }
        File.Move(part, path, true);
        return resumed;
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
