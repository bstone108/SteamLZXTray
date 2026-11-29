using System.Drawing;
using System.Windows.Forms.VisualStyles;

namespace SteamLZXTray;

/// <summary>
/// "Exclusion list" tab: installed Steam games and custom folders, with instant-apply checkboxes.
/// A fixed bottom strip (outside the scrolling list) holds the note and Add folder.
/// Pending rows are red; Complete (decompressed) rows are green; unchecked rows stay the default look.
/// The list is an owner-drawn ListBox that draws its own checkbox: a CheckedListBox paints its own rows and ignores
/// custom row colours, and it toggles on a click anywhere in the row. Only a click on the checkbox toggles here.
/// </summary>
internal sealed partial class MainForm
{
    private ListBox _lstGames = null!;

    private static readonly Color PendingBack = Color.FromArgb(255, 228, 228);
    private static readonly Color PendingBackSelected = Color.FromArgb(255, 200, 200);
    private static readonly Color PendingFore = Color.FromArgb(176, 0, 0);
    private static readonly Color CompleteBack = Color.FromArgb(220, 240, 220);
    private static readonly Color CompleteBackSelected = Color.FromArgb(190, 225, 190);
    private static readonly Color CompleteFore = Color.FromArgb(0, 110, 40);

    private TabPage BuildGameListTab()
    {
        var page = new TabPage("Exclusion list") { Padding = new Padding(6), UseVisualStyleBackColor = true };

        _lstGames = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            HorizontalScrollbar = true,
            Margin = new Padding(0, 0, 0, 6),
            DrawMode = DrawMode.OwnerDrawFixed,
        };
        _lstGames.ItemHeight = Math.Max(_lstGames.Font.Height + 4, 18);
        _lstGames.DrawItem += GameListDrawItem;
        _lstGames.MouseDown += GameListMouseDown;
        _lstGames.KeyDown += GameListKeyDown;

        var note = new Label
        {
            Text = "Checked games are skipped and stay decompressed.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 3, 12, 0),
            Anchor = AnchorStyles.Left | AnchorStyles.Top,
        };
        var btnAdd = new Button
        {
            Text = "Add folder...",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 0),
            Anchor = AnchorStyles.Right | AnchorStyles.Top,
        };
        btnAdd.Click += (_, _) => AddFolder();

        // Fixed strip: note + Add folder, docked at the bottom just above the tab border.
        var strip = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
            Padding = new Padding(0, 2, 0, 0),
        };
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        strip.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        strip.Controls.Add(note, 0, 0);
        strip.Controls.Add(btnAdd, 1, 0);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(_lstGames, 0, 0);
        root.Controls.Add(strip, 0, 1);
        page.Controls.Add(root);
        return page;
    }

    private Size GameListGlyphSize()
    {
        using var g = _lstGames.CreateGraphics();
        return CheckBoxRenderer.GetGlyphSize(g, CheckBoxState.CheckedNormal);
    }

    /// <summary>Only a click on the checkbox itself toggles a row (clicking elsewhere just selects it).</summary>
    private void GameListMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        int index = _lstGames.IndexFromPoint(e.Location);
        if (index < 0 || index >= _lstGames.Items.Count) return;
        if (GameListRows.IsOnCheckbox(e.Location, _lstGames.GetItemRectangle(index), GameListGlyphSize()))
            ToggleGameListItem(index);
    }

    /// <summary>Space toggles the selected row, as a checkbox list does.</summary>
    private void GameListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Space || _lstGames.SelectedIndex < 0) return;
        ToggleGameListItem(_lstGames.SelectedIndex);
        e.Handled = true;
    }

    private void ToggleGameListItem(int index)
    {
        if (_lstGames.Items[index] is not ExcludableItem item) return;
        bool excluded = !item.Excluded;
        // Preview the row colour immediately; SetGameExcluded persists Pending/Complete.
        item.Excluded = excluded;
        item.Pending = excluded;
        item.Complete = false;
        _lstGames.Invalidate(_lstGames.GetItemRectangle(index));
        _engine.SetGameExcluded(item.Key, excluded);
    }

    private void GameListDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _lstGames.Items.Count) return;
        var item = _lstGames.Items[e.Index] as ExcludableItem;
        bool isChecked = item?.Excluded ?? false;
        bool selected = (e.State & DrawItemState.Selected) != 0;

        Color back, fore;
        switch (GameListRows.Classify(isChecked, item?.Pending ?? false, item?.Complete ?? false))
        {
            case GameRowKind.Complete:
                back = selected ? CompleteBackSelected : CompleteBack;
                fore = CompleteFore;
                break;
            case GameRowKind.Pending:
                back = selected ? PendingBackSelected : PendingBack;
                fore = PendingFore;
                break;
            default:
                back = selected ? SystemColors.Highlight : _lstGames.BackColor;
                fore = selected ? SystemColors.HighlightText : _lstGames.ForeColor;
                break;
        }

        using (var brush = new SolidBrush(back))
            e.Graphics.FillRectangle(brush, e.Bounds);

        var glyph = CheckBoxRenderer.GetGlyphSize(e.Graphics, CheckBoxState.CheckedNormal);
        var box = GameListRows.CheckboxRect(e.Bounds, glyph);
        CheckBoxRenderer.DrawCheckBox(e.Graphics, box.Location,
            isChecked ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal);

        int textLeft = box.Right + 4;
        var textRect = new Rectangle(textLeft, e.Bounds.Y, Math.Max(0, e.Bounds.Right - textLeft - 2), e.Bounds.Height);
        string text = _lstGames.GetItemText(_lstGames.Items[e.Index]) ?? "";
        TextRenderer.DrawText(e.Graphics, text, e.Font ?? _lstGames.Font, textRect, fore,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if ((e.State & DrawItemState.Focus) != 0 && (e.State & DrawItemState.NoFocusRect) == 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds);
    }

    private void RefreshGameList()
    {
        if (_lstGames == null) return;
        var items = _engine.GetGameListItems();

        // Checking a box triggers a library refresh, which used to Clear+re-add and jump to the top.
        // If the items are the same, only update the check marks and Pending/Complete colours in place.
        if (GameListItemsMatch(items))
        {
            bool changed = false;
            for (int i = 0; i < items.Count; i++)
            {
                if (_lstGames.Items[i] is not ExcludableItem cur) continue;
                if (cur.Excluded != items[i].Excluded || cur.Pending != items[i].Pending || cur.Complete != items[i].Complete)
                {
                    cur.Excluded = items[i].Excluded;
                    cur.Pending = items[i].Pending;
                    cur.Complete = items[i].Complete;
                    changed = true;
                }
            }
            if (changed) _lstGames.Invalidate();
            return;
        }

        int top = _lstGames.TopIndex;
        int selected = _lstGames.SelectedIndex;
        string? topKey = GameListKeyAt(top);
        string? selectedKey = GameListKeyAt(selected);

        _lstGames.BeginUpdate();
        _lstGames.Items.Clear();
        foreach (var item in items)
            _lstGames.Items.Add(item);
        _lstGames.EndUpdate();

        if (_lstGames.Items.Count == 0) return;
        int newSelected = IndexOfGameListKey(selectedKey);
        _lstGames.SelectedIndex = newSelected >= 0 ? newSelected
            : Math.Clamp(selected, -1, _lstGames.Items.Count - 1);
        int newTop = IndexOfGameListKey(topKey);
        _lstGames.TopIndex = Math.Clamp(newTop >= 0 ? newTop : top, 0, _lstGames.Items.Count - 1);
    }

    private bool GameListItemsMatch(List<ExcludableItem> items)
    {
        if (_lstGames.Items.Count != items.Count) return false;
        for (int i = 0; i < items.Count; i++)
        {
            if (_lstGames.Items[i] is not ExcludableItem cur
                || !cur.Key.Equals(items[i].Key, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(cur.DisplayName, items[i].DisplayName, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private string? GameListKeyAt(int index) =>
        index >= 0 && index < _lstGames.Items.Count && _lstGames.Items[index] is ExcludableItem item
            ? item.Key : null;

    private int IndexOfGameListKey(string? key)
    {
        if (key == null) return -1;
        for (int i = 0; i < _lstGames.Items.Count; i++)
            if (_lstGames.Items[i] is ExcludableItem item && item.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}
