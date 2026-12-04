using System.Diagnostics;
using System.Drawing;

namespace SteamLZXTray;

/// <summary>Read-only "Info" tab: name, version, author, project link and credits.</summary>
internal static class InfoTab
{
    public const string GithubUrl = "https://github.com/bstone108/SteamLZXTray";

    public static TabPage Build()
    {
        var page = new TabPage("Info") { Padding = new Padding(6) };
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = SystemColors.Window };
        var t = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(8, 8, 8, 16),
            BackColor = SystemColors.Window,
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var baseFont = SystemFonts.MessageBoxFont ?? Control.DefaultFont;
        var titleFont = new Font(baseFont.FontFamily, 11f, FontStyle.Bold);
        var bodyFont = new Font(baseFont.FontFamily, 9.5f, FontStyle.Regular);

        void Add(Control c, int extraTop = 0, int extraBottom = 8)
        {
            c.Margin = new Padding(0, extraTop, 0, extraBottom);
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.Controls.Add(c, 0, t.RowCount++);
        }

        Label TextLabel(string text, Font font) => new()
        {
            Text = text,
            Font = font,
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = SystemColors.WindowText,
        };

        Add(TextLabel("Steam LZX Tray", titleFont), extraBottom: 2);
        Add(TextLabel("Version " + AppInfo.Version, bodyFont), extraBottom: 16);

        Add(TextLabel("Made by Brandon Stone", bodyFont), extraBottom: 2);
        var link = new LinkLabel
        {
            Text = "github.com/bstone108/SteamLZXTray",
            Font = bodyFont,
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            LinkColor = SystemColors.HotTrack,
            ActiveLinkColor = SystemColors.HotTrack,
            VisitedLinkColor = SystemColors.HotTrack,
        };
        link.Links.Add(0, link.Text.Length, GithubUrl);
        link.LinkClicked += (_, e) =>
        {
            string url = e.Link?.LinkData as string ?? GithubUrl;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write("Could not open " + url + ": " + ex.Message); }
        };
        Add(link, extraBottom: 16);

        Add(TextLabel(
            "Steam LZX Tray quietly compresses your Steam games in the background using Windows' built-in LZX compression, saving disk space without changing how the games run. It keeps up with new installs and updates automatically.",
            bodyFont), extraBottom: 16);

        Add(TextLabel("Built with .NET and Windows Forms, © .NET Foundation and Contributors, MIT License.", bodyFont), extraBottom: 8);
        Add(TextLabel("Compression is performed by Windows' built-in Windows Overlay Filter (WOF), the same engine behind compact.exe.", bodyFont), extraBottom: 0);

        scroll.Resize += (_, _) =>
        {
            int w = Math.Max(100, scroll.ClientSize.Width - t.Padding.Horizontal - 8);
            foreach (Control c in t.Controls)
                if (c is Label or LinkLabel) c.MaximumSize = new Size(w, 0);
        };
        scroll.Controls.Add(t);
        page.Controls.Add(scroll);
        return page;
    }
}
