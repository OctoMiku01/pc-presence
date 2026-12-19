using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace PcPresence;

/// <summary>
/// The tray icon: left click opens the window, right click a menu (what plays, Sharing, Open,
/// Quit). The icon is the app's play button, grey while Sharing is off.
/// </summary>
public sealed class Tray : IDisposable
{
    private readonly App app;
    private readonly Forms.NotifyIcon icon;
    private readonly ContextMenu menu;
    private readonly MenuItem header;
    private readonly MenuItem sharing;
    private readonly Window anchor;
    private readonly Icon onIcon, offIcon;
    private bool? shownOn;
    private bool disposed;

    public Tray(App app)
    {
        this.app = app;
        int size = Forms.SystemInformation.SmallIconSize.Width;
        onIcon = Draw(size, Color.FromArgb(0x39, 0xC5, 0xBB));
        offIcon = Draw(size, Color.FromArgb(0x8A, 0x8A, 0x8A));

        header = new MenuItem { IsEnabled = false };
        sharing = new MenuItem { Header = "Sharing", IsCheckable = true };
        sharing.Click += (_, _) => app.SetSharing(sharing.IsChecked);
        var open = new MenuItem { Header = "Open pc-presence", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => app.ShowWindow();
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += (_, _) => app.Quit();
        menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());
        menu.Items.Add(sharing);
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(quit);

        // The menu needs a window of the app in front, or it doesn't close when clicking elsewhere.
        anchor = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize,
            Width = 1, Height = 1, Left = -32000, Top = -32000, Title = "pc-presence menu",
        };
        menu.PlacementTarget = anchor;

        icon = new Forms.NotifyIcon { Icon = onIcon, Text = "pc-presence", Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) app.ShowWindow();
            else if (e.Button == Forms.MouseButtons.Right) OpenMenu();
        };
    }

    private void OpenMenu()
    {
        anchor.Show();
        SetForegroundWindow(new WindowInteropHelper(anchor).Handle);
        menu.IsOpen = true;
    }

    /// <summary>Updates tooltip, menu and icon.</summary>
    public void Show(NowState? now, bool sharingOn, string? error)
    {
        string line = !sharingOn ? "Sharing is off"
            : now == null ? "Nothing playing"
            : $"{(now.Reported ? (now.Playing ? "Watching" : "Paused") : "Seen")}: {now.Title}";
        if (sharingOn && error != null) line += $" (website: {error})";
        header.Header = line.Length > 60 ? line[..59] + "…" : line;
        sharing.IsChecked = sharingOn;
        string tip = "pc-presence – " + line;
        icon.Text = tip.Length > 127 ? tip[..126] + "…" : tip;
        if (shownOn != sharingOn)
        {
            shownOn = sharingOn;
            icon.Icon = sharingOn ? onIcon : offIcon;
        }
    }

    private static Icon Draw(int size, Color color)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = size / 48f;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 2 * k, 2 * k, 44 * k, 44 * k);
            g.FillPolygon(Brushes.White, new[] { new PointF(19 * k, 15 * k), new PointF(34 * k, 24 * k), new PointF(19 * k, 33 * k) });
        }
        IntPtr handle = bitmap.GetHicon();
        using var temp = Icon.FromHandle(handle);
        var copy = (Icon)temp.Clone();
        DestroyIcon(handle);
        return copy;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        icon.Visible = false;
        icon.Dispose();
        anchor.Close();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
}
