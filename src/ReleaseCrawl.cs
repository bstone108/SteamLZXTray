using System.Net.Http.Headers;
using System.Text.Json;

namespace SteamLZXTray;

/// <summary>One published (or listed) GitHub release and the download URLs (and asset ids) of its assets.</summary>
internal sealed class ReleaseAssetList
{
    public string Tag { get; init; } = "";
    public Version? Version { get; init; }
    public bool Draft { get; init; }
    public bool Prerelease { get; init; }
    public List<string> AssetNames { get; init; } = new();
    public Dictionary<string, string> AssetUrls { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>GitHub asset ids; a re-uploaded asset gets a new id, so a remembered failure no longer applies to it.</summary>
    public Dictionary<string, long> AssetIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One downloadable update: a release and the flavor exe (or the installer) to fetch from it.</summary>
internal sealed record ReleasePick(string Tag, Version Version, string ExeName, string ExeUrl, string SumsUrl, long AssetId = 0)
{
    public bool IsInstaller => Flavors.IsInstallerAsset(ExeName);
}

/// <summary>
/// Orders the updates to try from the GitHub Releases list: every published, non-draft, non-prerelease release that is
/// newer than the running version (and not below <c>required</c> when set) and has this flavor's exe plus
/// SHA256SUMS.txt, newest first; then SteamLZXTray.exe (the native installer) on those newer releases, newest first. The
/// updater tries them in order, so a missing or broken newest release falls back to the next one instead of stalling.
/// Never offers a version older than or equal to the running copy. The updater lists releases once per check
/// (paginating only when needed).
/// </summary>
internal static class ReleaseCrawl
{
    public const string ReleasesUrl = "https://api.github.com/repos/bstone108/SteamLZXTray/releases?per_page=100";

    /// <summary>All usable updates, best first (see the class summary). <paramref name="skip"/> drops known-broken ones.</summary>
    public static IReadOnlyList<ReleasePick> Candidates(IEnumerable<ReleaseAssetList> releases, Version running, AppFlavor flavor,
        Version? required = null, Func<ReleasePick, bool>? skip = null)
    {
        var list = releases as IReadOnlyCollection<ReleaseAssetList> ?? releases.ToList();
        var flavorPicks = Matching(list, running, required, r => Flavors.PickReleaseExe(flavor, r.AssetNames));
        var installerPicks = Matching(list, running, required, PickInstaller);
        return flavorPicks.Concat(installerPicks).Where(p => skip == null || !skip(p)).ToList();
    }

    /// <summary>The best update (first of <see cref="Candidates"/>), or null.</summary>
    public static ReleasePick? Pick(IEnumerable<ReleaseAssetList> releases, Version running, AppFlavor flavor, Version? required = null) =>
        Candidates(releases, running, flavor, required).FirstOrDefault();

    static IEnumerable<ReleasePick> Matching(IEnumerable<ReleaseAssetList> releases, Version running, Version? required,
        Func<ReleaseAssetList, string?> exeOf)
    {
        var picks = new List<ReleasePick>();
        foreach (var r in releases)
        {
            if (r.Draft || r.Prerelease) continue;
            if (r.Version is not Version v) continue;
            if (v <= running) continue;
            if (required != null && v < required) continue;
            string? exe = exeOf(r);
            if (exe == null) continue;
            if (!r.AssetUrls.TryGetValue(exe, out var exeUrl) || string.IsNullOrEmpty(exeUrl)) continue;
            if (!TrySumsUrl(r, out var sumsUrl) || string.IsNullOrEmpty(sumsUrl)) continue;
            if (picks.Exists(p => p.Version == v)) continue; // the same version listed twice: keep the first
            picks.Add(new ReleasePick(r.Tag, v, exe, exeUrl, sumsUrl, r.AssetIds.TryGetValue(exe, out long id) ? id : 0));
        }
        return picks.OrderByDescending(p => p.Version);
    }

    static string? PickInstaller(ReleaseAssetList r)
    {
        foreach (var have in r.AssetNames)
            if (Flavors.IsInstallerAsset(have)) return Flavors.InstallerExe;
        return null;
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
        var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (el.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                names.Add(name);
                urls[name] = url;
                if (a.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out long id)) ids[name] = id;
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
            AssetIds = ids,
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
