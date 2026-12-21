using System;
using System.Collections.Generic;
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
/// The tray icon: left click opens the window, right click opens a menu (status, Sharing, Snooze,
/// Hide current video, Open, Quit). The icon displays a subtle corner status dot matching state.
/// </summary>
public sealed class Tray : IDisposable
{
    private enum TrayState
    {
        Watching,
        Paused,
        Error,
        Idle,
        Off,
        Snoozed,
    }

    private readonly App app;
    private readonly Forms.NotifyIcon icon;
    private readonly ContextMenu menu;
    private readonly MenuItem header;
    private readonly MenuItem sharing;
    private readonly MenuItem snoozeMenu;
    private readonly MenuItem resumeItem;
    private readonly MenuItem hideMenu;
    private readonly MenuItem hideTitleItem;
    private readonly MenuItem hideChannelItem;
    private readonly Window anchor;
    private readonly Dictionary<TrayState, Icon> icons = new();
    private TrayState? shownState;
    private NowState? currentNow;
    private bool disposed;

    public Tray(App app)
    {
        this.app = app;
        int size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        var mikuTeal = Color.FromArgb(0x39, 0xC5, 0xBB);
        var grey = Color.FromArgb(0x8A, 0x8A, 0x8A);

        icons[TrayState.Watching] = Draw(size, mikuTeal, Color.FromArgb(0x22, 0xC5, 0x5E));
        icons[TrayState.Paused]   = Draw(size, mikuTeal, Color.FromArgb(0xF5, 0x9E, 0x0B));
        icons[TrayState.Error]    = Draw(size, mikuTeal, Color.FromArgb(0xEF, 0x44, 0x44));
        icons[TrayState.Idle]     = Draw(size, mikuTeal, null);
        icons[TrayState.Off]      = Draw(size, grey, null);
        icons[TrayState.Snoozed]  = Draw(size, grey, mikuTeal);

        header = new MenuItem { IsEnabled = false };
        sharing = new MenuItem { Header = "Sharing", IsCheckable = true };
        sharing.Click += (_, _) => app.SetSharing(sharing.IsChecked);

        snoozeMenu = new MenuItem { Header = "Snooze" };
        snoozeMenu.Items.Add(MakeSnoozeItem("30 minutes", () => DateTimeOffset.Now.AddMinutes(30)));
        snoozeMenu.Items.Add(MakeSnoozeItem("1 hour", () => DateTimeOffset.Now.AddHours(1)));
        snoozeMenu.Items.Add(MakeSnoozeItem("2 hours", () => DateTimeOffset.Now.AddHours(2)));
        snoozeMenu.Items.Add(MakeSnoozeItem("Until tomorrow", () => new DateTimeOffset(DateTime.Today.AddDays(1))));
        var snoozeSep = new Separator();
        resumeItem = new MenuItem { Header = "Resume now" };
        resumeItem.Click += (_, _) => app.ResumeNow();
        snoozeMenu.Items.Add(snoozeSep);
        snoozeMenu.Items.Add(resumeItem);

        hideTitleItem = new MenuItem { Header = "Hide this title" };
        hideTitleItem.Click += (_, _) => { if (currentNow != null) app.AddHideRule(currentNow.Title); };
        hideChannelItem = new MenuItem { Header = "Hide this channel" };
        hideChannelItem.Click += (_, _) => { if (currentNow != null) app.AddHideRule(currentNow.Channel); };
        hideMenu = new MenuItem { Header = "Hide current video", Visibility = Visibility.Collapsed };
        hideMenu.Items.Add(hideTitleItem);
        hideMenu.Items.Add(hideChannelItem);

        var open = new MenuItem { Header = "Open pc-presence", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => app.ShowWindow();
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += (_, _) => app.Quit();

        menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());
        menu.Items.Add(sharing);
        menu.Items.Add(snoozeMenu);
        menu.Items.Add(hideMenu);
        menu.Items.Add(new Separator());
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

        icon = new Forms.NotifyIcon { Icon = icons[TrayState.Idle], Text = "pc-presence", Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) app.ShowWindow();
            else if (e.Button == Forms.MouseButtons.Right) OpenMenu();
        };
        icon.BalloonTipClicked += (_, _) => app.ShowWindow();
    }

    private MenuItem MakeSnoozeItem(string label, Func<DateTimeOffset> untilFactory)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => app.Snooze(untilFactory());
        return item;
    }

    private void OpenMenu()
    {
        anchor.Show();
        SetForegroundWindow(new WindowInteropHelper(anchor).Handle);
        menu.IsOpen = true;
    }

    /// <summary>Shows a one-time balloon notification when a newer release is found in the background.</summary>
    public void ShowUpdateNotification(string version)
    {
        if (disposed) return;
        icon.ShowBalloonTip(
            5000,
            "pc-presence update available",
            $"Version {version} is available. Click to open pc-presence.",
            Forms.ToolTipIcon.Info);
    }

    /// <summary>Updates tooltip, menu and icon.</summary>
    public void Show(NowState? now, bool sharingOn, bool isSnoozed, DateTimeOffset? snoozeUntil, string? error)
    {
        currentNow = now;
        string line;
        if (!sharingOn) line = "Sharing is off";
        else if (isSnoozed && snoozeUntil is DateTimeOffset u)
            line = u.LocalDateTime.Date == DateTime.Today
                ? $"Snoozed until {u.LocalDateTime:HH:mm}"
                : $"Snoozed until {u.LocalDateTime:HH:mm} (tomorrow)";
        else if (now == null) line = "Nothing playing";
        else line = $"{(now.Reported ? (now.Playing ? "Watching" : "Paused") : "Seen")}: {now.Title}";

        if (sharingOn && !isSnoozed && error != null) line += $" (website: {error})";
        header.Header = line.Length > 60 ? line[..59] + "…" : line;
        sharing.IsChecked = sharingOn && !isSnoozed;

        // Snooze menu visibility & Resume item.
        snoozeMenu.IsEnabled = sharingOn;
        resumeItem.Visibility = isSnoozed ? Visibility.Visible : Visibility.Collapsed;
        if (snoozeMenu.Items[4] is Separator sep)
            sep.Visibility = isSnoozed ? Visibility.Visible : Visibility.Collapsed;

        // Quick-hide submenu when a video is active.
        bool canHide = sharingOn && !isSnoozed && now != null;
        hideMenu.Visibility = canHide ? Visibility.Visible : Visibility.Collapsed;
        if (canHide && now != null)
        {
            hideChannelItem.IsEnabled = !string.IsNullOrWhiteSpace(now.Channel);
            hideTitleItem.ToolTip = now.Title;
            hideChannelItem.ToolTip = string.IsNullOrWhiteSpace(now.Channel) ? null : now.Channel;
        }

        string tip = "pc-presence – " + line;
        icon.Text = tip.Length > 127 ? tip[..126] + "…" : tip;

        TrayState nextState = !sharingOn ? TrayState.Off
            : isSnoozed ? TrayState.Snoozed
            : error != null ? TrayState.Error
            : now is { Reported: true, Playing: true } ? TrayState.Watching
            : now is { Reported: true, Playing: false } ? TrayState.Paused
            : TrayState.Idle;

        if (shownState != nextState)
        {
            shownState = nextState;
            icon.Icon = icons[nextState];
        }
    }

    private static Icon Draw(int size, Color color, Color? dotColor)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = size / 48f;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 2 * k, 2 * k, 44 * k, 44 * k);
            g.FillPolygon(Brushes.White, new[]
            {
                new PointF(19 * k, 15 * k),
                new PointF(34 * k, 24 * k),
                new PointF(19 * k, 33 * k),
            });

            if (dotColor is Color dc)
            {
                // Crisp status dot in bottom-right corner with a thin white separator ring.
                float d = 16 * k;
                float x = 46 * k - d;
                float y = 46 * k - d;
                using var ring = new SolidBrush(Color.White);
                g.FillEllipse(ring, x - 2.5f * k, y - 2.5f * k, d + 5f * k, d + 5f * k);
                using var dot = new SolidBrush(dc);
                g.FillEllipse(dot, x, y, d, d);
            }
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
        foreach (var cached in icons.Values) cached.Dispose();
        icons.Clear();
        anchor.Close();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
}
