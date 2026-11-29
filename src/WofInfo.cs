namespace SteamLZXTray;

/// <summary>Result of asking the WOF filter whether a file is externally backed (compressed).</summary>
internal enum WofState { NotBacked, BackedLzx, BackedOther, Unknown }

/// <summary>
/// Pure helpers for WOF results. WOF hides its reparse tag from directory listings, fsutil and
/// GetFileAttributes, so the only reliable signals are FSCTL_GET_EXTERNAL_BACKING / WofIsExternalFile
/// and the real allocation size (GetCompressedFileSize).
/// </summary>
internal static class WofInfo
{
    public const uint ProviderWim = 1;
    public const uint ProviderFile = 2;
    public const uint AlgorithmLzx = 1;

    /// <summary>
    /// Parse the output of a successful FSCTL_GET_EXTERNAL_BACKING:
    /// WOF_EXTERNAL_INFO { Version, Provider } then FILE_PROVIDER_EXTERNAL_INFO_V1 { Version, Algorithm, Flags }.
    /// A successful call always means the file is externally backed.
    /// </summary>
    public static WofState ParseBacking(byte[]? buf, int length)
    {
        if (buf == null || length < 8) return WofState.BackedOther;
        uint provider = BitConverter.ToUInt32(buf, 4);
        if (provider == ProviderFile && length >= 16 && buf.Length >= 16)
            return BitConverter.ToUInt32(buf, 12) == AlgorithmLzx ? WofState.BackedLzx : WofState.BackedOther;
        return WofState.BackedOther;
    }

    public static bool IsBacked(WofState s) => s is WofState.BackedLzx or WofState.BackedOther;

    /// <summary>Real bytes saved: allocation before minus allocation after (never negative).</summary>
    public static long SavedBytes(long allocBefore, long allocAfter) =>
        allocBefore > allocAfter && allocAfter >= 0 ? allocBefore - allocAfter : 0;

    /// <summary>
    /// What one file contributes to a game's saved figure: logical size minus size on disk, only when the real WOF
    /// query says LZX and the allocation really is smaller. Everything else (plain files, other algorithms) is 0.
    /// </summary>
    public static long CountedSavings(long logicalSize, long allocation, WofState state) =>
        state == WofState.BackedLzx && allocation >= 0 && allocation < logicalSize ? logicalSize - allocation : 0;
}
