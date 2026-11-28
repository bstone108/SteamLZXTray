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
        _loadingGameList = true;
        try
        {
            var items = _engine.GetGameListItems();
            _lstGames.BeginUpdate();
            _lstGames.Items.Clear();
            foreach (var item in items)
                _lstGames.Items.Add(item, item.Excluded);
            _lstGames.EndUpdate();
        }
        finally { _loadingGameList = false; }
    }
}
