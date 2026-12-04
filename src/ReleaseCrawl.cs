using System.Net.Http.Headers;
using System.Text.Json;

namespace SteamLZXTray;

/// <summary>One published (or listed) GitHub release and the download URLs of its assets.</summary>
internal sealed class ReleaseAssetList
{
    public string Tag { get; init; } = "";
    public Version? Version { get; init; }
    public bool Draft { get; init; }
    public bool Prerelease { get; init; }
    public List<string> AssetNames { get; init; } = new();
    public Dictionary<string, string> AssetUrls { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>The release and flavor-specific exe chosen by <see cref="ReleaseCrawl.Pick"/>.</summary>
internal sealed record ReleasePick(string Tag, Version Version, string ExeName, string ExeUrl, string SumsUrl);

/// <summary>
/// Picks an update from the GitHub Releases list (newest first): the newest published, non-draft, non-prerelease
/// release that is newer than the running version and that contains this flavor's exe (current name, then aliases)
/// plus SHA256SUMS.txt. If no newer release has the flavor's file (for example after a future rename), falls back to
/// SteamLZXTray.exe (the native installer) on the newest still-newer release that has it and SHA256SUMS.txt. Never
/// picks a version older than or equal to the running copy, and never below <c>required</c> when that is set.
/// The updater lists releases once per check (paginating only when needed).
/// </summary>
internal static class ReleaseCrawl
{
    public const string ReleasesUrl = "https://api.github.com/repos/bstone108/SteamLZXTray/releases?per_page=100";

    public static ReleasePick? Pick(IEnumerable<ReleaseAssetList> releases, Version running, AppFlavor flavor, Version? required = null)
    {
        return PickMatching(releases, running, required, flavorOnly: true, flavor)
            ?? PickMatching(releases, running, required, flavorOnly: false, flavor);
    }

    static ReleasePick? PickMatching(IEnumerable<ReleaseAssetList> releases, Version running, Version? required, bool flavorOnly, AppFlavor flavor)
    {
        ReleasePick? best = null;
        foreach (var r in releases)
        {
            if (r.Draft || r.Prerelease) continue;
            if (r.Version is not Version v) continue;
            if (v <= running) continue;
            if (required != null && v < required) continue;
            string? exe = flavorOnly
                ? Flavors.PickReleaseExe(flavor, r.AssetNames)
                : PickInstaller(r);
            if (exe == null) continue;
            if (!r.AssetUrls.TryGetValue(exe, out var exeUrl) || string.IsNullOrEmpty(exeUrl)) continue;
            if (!TrySumsUrl(r, out var sumsUrl) || string.IsNullOrEmpty(sumsUrl)) continue;
            if (best == null || v > best.Version)
                best = new ReleasePick(r.Tag, v, exe, exeUrl, sumsUrl);
        }
        return best;
    }

    static string? PickInstaller(ReleaseAssetList r)
    {
        foreach (var have in r.AssetNames)
            if (Flavors.IsInstallerAsset(have)) return Flavors.InstallerExe;
        return null;
    }

    /// <summary>
    /// Newest published installer (SteamLZXTray.exe + SHA256SUMS.txt) that is newer than
    /// <paramref name="self"/> and, when set, newer than <paramref name="installed"/>.
    /// The native installer uses this when no flavor asset is available; the caller must
    /// still refuse to relaunch when the downloaded file is the same version or hash as itself.
    /// </summary>
    public static ReleasePick? PickNewerInstaller(IEnumerable<ReleaseAssetList> releases, Version self, Version? installed = null)
    {
        ReleasePick? best = null;
        foreach (var r in releases)
        {
            if (r.Draft || r.Prerelease) continue;
            if (r.Version is not Version v) continue;
            if (v <= self) continue;
            if (installed != null && v <= installed) continue;
            string? exe = PickInstaller(r);
            if (exe == null) continue;
            if (!r.AssetUrls.TryGetValue(exe, out var exeUrl) || string.IsNullOrEmpty(exeUrl)) continue;
            if (!TrySumsUrl(r, out var sumsUrl) || string.IsNullOrEmpty(sumsUrl)) continue;
            if (best == null || v > best.Version)
                best = new ReleasePick(r.Tag, v, exe, exeUrl, sumsUrl);
        }
        return best;
    }

    static bool TrySumsUrl(ReleaseAssetList r, out string? url)
    {
        foreach (var name in r.AssetNames)
        {
            if (!name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) continue;
            if (r.AssetUrls.TryGetValue(name, out url) && !string.IsNullOrEmpty(url)) return true;
        }
        url = null;
        return false;
    }

    /// <summary>Parse one page of the GitHub /releases array (or an empty list if the payload is not an array).</summary>
    public static List<ReleaseAssetList> ParsePage(string json)
    {
        var list = new List<ReleaseAssetList>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var el in doc.RootElement.EnumerateArray())
            if (ParseOne(el) is { } one) list.Add(one);
        return list;
    }

    public static ReleaseAssetList? ParseOne(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string tag = el.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        bool draft = el.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
        bool pre = el.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
        var names = new List<string>();
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (el.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                names.Add(name);
                urls[name] = url;
            }
        }
        return new ReleaseAssetList
        {
            Tag = tag,
            Version = Versions.Parse(tag),
            Draft = draft,
            Prerelease = pre,
            AssetNames = names,
            AssetUrls = urls,
        };
    }

    /// <summary>The rel=next URL from a GitHub Link header, or null.</summary>
    public static string? NextPageUrl(string? linkHeader)
    {
        if (string.IsNullOrWhiteSpace(linkHeader)) return null;
        foreach (var raw in linkHeader.Split(','))
        {
            string part = raw.Trim();
            int rel = part.IndexOf("rel=", StringComparison.OrdinalIgnoreCase);
            if (rel < 0) continue;
            string relVal = part[(rel + 4)..].Trim().Trim('"', '\'', ';', ' ', '\t');
            if (!relVal.StartsWith("next", StringComparison.OrdinalIgnoreCase)) continue;
            int lt = part.IndexOf('<');
            int gt = part.IndexOf('>');
            if (lt >= 0 && gt > lt) return part[(lt + 1)..gt].Trim();
        }
        return null;
    }

    public static string? NextPageUrl(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out var values)) return null;
        foreach (var v in values)
        {
            var next = NextPageUrl(v);
            if (next != null) return next;
        }
        return null;
    }
}
