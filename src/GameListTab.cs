using System.Drawing;

namespace SteamLZXTray;

/// <summary>
/// "Exclusion list" tab: installed Steam games and custom folders, with instant-apply checkboxes.
/// A fixed bottom strip (outside the scrolling list) holds the note and Add folder.
/// </summary>
internal sealed partial class MainForm
{
    private CheckedListBox _lstGames = null!;
    private bool _loadingGameList;

    private TabPage BuildGameListTab()
    {
        var page = new TabPage("Exclusion list") { Padding = new Padding(6), UseVisualStyleBackColor = true };

        _lstGames = new CheckedListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            CheckOnClick = true,
            HorizontalScrollbar = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        _lstGames.ItemCheck += GameListItemCheck;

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

    private void GameListItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_loadingGameList) return;
        if (_lstGames.Items[e.Index] is not ExcludableItem item) return;
        bool excluded = e.NewValue == CheckState.Checked;
        // ItemCheck fires before the box updates; apply immediately and persist.
        BeginInvoke(new Action(() => _engine.SetGameExcluded(item.Key, excluded)));
    }

    private void RefreshGameList()
    {
        if (_lstGames == null) return;
        var items = _engine.GetGameListItems();
        _loadingGameList = true;
        try
        {
            // Checking a box triggers a library refresh, which used to Clear+re-add and jump to the top.
            // If the items are the same, only update check marks so scroll and selection stay put.
            if (GameListItemsMatch(items))
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (_lstGames.GetItemChecked(i) != items[i].Excluded)
                        _lstGames.SetItemChecked(i, items[i].Excluded);
                }
                return;
            }

            int top = _lstGames.TopIndex;
            int selected = _lstGames.SelectedIndex;
            string? topKey = GameListKeyAt(top);
            string? selectedKey = GameListKeyAt(selected);

            _lstGames.BeginUpdate();
            _lstGames.Items.Clear();
            foreach (var item in items)
                _lstGames.Items.Add(item, item.Excluded);
            _lstGames.EndUpdate();

            if (_lstGames.Items.Count == 0) return;
            int newSelected = IndexOfGameListKey(selectedKey);
            _lstGames.SelectedIndex = newSelected >= 0 ? newSelected
                : Math.Clamp(selected, -1, _lstGames.Items.Count - 1);
            int newTop = IndexOfGameListKey(topKey);
            _lstGames.TopIndex = Math.Clamp(newTop >= 0 ? newTop : top, 0, _lstGames.Items.Count - 1);
        }
        finally { _loadingGameList = false; }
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
