namespace SteamLZXTray;

/// <summary>
/// Exclusion-list Pending/Complete changes the open window has to see without a library rescan.
/// A finished decompress used to save and return while the worker was already idle, so the
/// row stayed red until the window was hidden and shown again.
/// Persist first, then notify, on the worker or the UI thread.
/// </summary>
internal static class ExclusionListSync
{
    /// <summary>Copy the saved flags onto the rows the Exclusion list paints. Same values the open list reads back.</summary>
    public static void ApplyFlags(IEnumerable<ExcludableItem> items, AppSettings settings, RunState state)
    {
        foreach (var item in items)
        {
            item.Excluded = settings.IsGameExcluded(item.Key);
            item.Pending = state.IsDecompressPending(item.Key);
            item.Complete = state.IsDecompressComplete(item.Key);
        }
    }

    /// <summary>Persist, then tell the UI. <paramref name="persist"/> is <see cref="RunState.Save"/>, or a temp file in tests.</summary>
    public static void SaveAndNotify(Action persist, Action notify)
    {
        persist();
        notify();
    }

    /// <summary>
    /// A pending decompress finished for <paramref name="keys"/> — every app that shares the folder,
    /// so Half-Life 2 and its episodes turn green together. Each key that is still Pending becomes
    /// Complete. The save also persists a cleared stuck flag. Then <paramref name="notify"/> runs.
    /// </summary>
    public static void CompletePending(RunState state, IEnumerable<string> keys, Action persist, Action notify)
    {
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key) || !state.IsDecompressPending(key)) continue;
            state.SetDecompressComplete(key);
        }
        SaveAndNotify(persist, notify);
    }
}

/// <summary>An installed Steam game or existing custom folder that can be excluded.</summary>
internal sealed class ExcludableItem
{
    public string Key = "";
    public string DisplayName = "";
    public string Root = "";
    public string VolumeRoot = "";
    public string LibraryPath = "";
    public bool Excluded;
    /// <summary>Checked and waiting for (or mid) decompression; Exclusion list row is red.</summary>
    public bool Pending;
    /// <summary>Decompress job finished; Exclusion list row is green.</summary>
    public bool Complete;
    public override string ToString() => DisplayName;
}
