using System.Windows;
using Forms = System.Windows.Forms;

namespace Altrove.App;

/// <summary>
/// Altrove's icon in the notification area, while the app runs: a click opens the window, the menu also quits.
/// Closing the window with X only hides it, so a stream goes on.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _image;
    private Forms.ToolStripMenuItem? _update;

    public TrayIcon(Action open, Action exit)
    {
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Altrove.ico")).Stream)
            _image = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Apri Altrove", null, (_, _) => open());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Esci", null, (_, _) => exit());
        _icon = new Forms.NotifyIcon { Icon = _image, Text = "Altrove", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                open();
        };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    /// <summary>The tooltip; Windows takes at most 127 characters.</summary>
    public string Text
    {
        set => _icon.Text = value.Length > 127 ? value[..126] + "…" : value;
    }

    public void Notify(string title, string text) => _icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);

    /// <summary>A first menu item that installs the downloaded update (e.g. «Aggiorna alla 0.6.2»).</summary>
    public void OfferUpdate(string label, Action apply)
    {
        var menu = _icon.ContextMenuStrip!;
        if (_update is null)
        {
            _update = new Forms.ToolStripMenuItem(label, null, (_, _) => apply()) { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) };
            menu.Items.Insert(0, _update);
            menu.Items.Insert(1, new Forms.ToolStripSeparator());
        }
        else
        {
            _update.Text = label;
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _image.Dispose();
    }
}
