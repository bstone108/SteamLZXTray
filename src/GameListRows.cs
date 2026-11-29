using System.Drawing;

namespace SteamLZXTray;

internal enum GameRowKind { Default, Pending, Complete }

/// <summary>Pure rules for the Exclusion list rows: which colour a row gets and where the checkbox is.</summary>
internal static class GameListRows
{
    /// <summary>Distance from the row's left edge to the checkbox glyph.</summary>
    public const int GlyphLeft = 2;
    /// <summary>Extra pixels around the glyph that still count as a click on the checkbox.</summary>
    private const int HitSlop = 2;

    /// <summary>Unchecked rows keep the default look; checked rows are red while Pending and green once Complete.</summary>
    public static GameRowKind Classify(bool excluded, bool pending, bool complete) =>
        !excluded ? GameRowKind.Default
        : complete && !pending ? GameRowKind.Complete
        : GameRowKind.Pending;

    /// <summary>The checkbox glyph's rectangle inside a row.</summary>
    public static Rectangle CheckboxRect(Rectangle row, Size glyph) =>
        new(row.X + GlyphLeft, row.Y + Math.Max(0, (row.Height - glyph.Height) / 2), glyph.Width, glyph.Height);

    /// <summary>True only when the point is on the checkbox itself (a small tolerance, never outside the row).</summary>
    public static bool IsOnCheckbox(Point p, Rectangle row, Size glyph)
    {
        var box = CheckboxRect(row, glyph);
        box.Inflate(HitSlop, HitSlop);
        return Rectangle.Intersect(box, row).Contains(p);
    }
}
