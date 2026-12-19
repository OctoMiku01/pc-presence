using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PcPresence;

/// <summary>The window: what is reported now (counting on every second) and all settings.</summary>
public partial class MainWindow : Window
{
    private readonly App app;
    private readonly Config config;
    private readonly DispatcherTimer timer;
    private object? pictureShown;
    private bool updateFound;
    /// <summary>Set while Render sets the switches, so that isn't taken for a change.</summary>
    private bool rendering;

    public MainWindow(App app)
    {
        this.app = app;
        config = app.Config;
        InitializeComponent();
        UrlBox.Text = config.SiteUrl;
        TokenBox.Password = config.Token;
        HideBox.Text = string.Join(Environment.NewLine, config.Hide);
        AdsSwitch.IsChecked = config.DetectAds;
        ShowPause();
        VersionText.Text = "Version " + Updates.Installed;
        ShowApps();
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Render();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { timer.Start(); Render(); CheckForUpdate(false); }
            else timer.Stop();
        };
    }

    // ---------- Now ----------

    public void Render()
    {
        if (!IsVisible) return;
        var w = app.Watcher;
        var n = w.Now;
        bool sharing = config.Sharing;
        rendering = true;
        SharingSwitch.IsChecked = sharing;
        AutostartSwitch.IsChecked = Autostart.Enabled;
        rendering = false;
        SharingHint.Text = sharing ? "On: the website shows your videos" : "Off: nothing is sent to the website";
        AutostartHint.Text = Autostart.Enabled ? "Starts in the tray when you sign in"
            : Autostart.Elsewhere ? "Set up for another copy of pc-presence" : "Off: start it yourself";

        if (!sharing || n == null)
        {
            NowVideo.Visibility = NowProgress.Visibility = NowTimes.Visibility = Visibility.Collapsed;
            pictureShown = null;
            NowLabel.Text = !sharing ? "Sharing is off" : config.Token.Length == 0 ? "No token yet" : "Nothing playing";
        }
        else
        {
            NowVideo.Visibility = Visibility.Visible;
            string appName = AppName(n.App);
            NowLabel.Text = !n.Reported ? $"Seen in {appName} · shows after {config.MinSeconds} s"
                : $"{(n.Playing ? "Watching" : "Paused")} · {appName}";
            NowTitle.Text = n.Title;
            NowChannel.Text = n.Channel;
            NowChannel.Visibility = n.Channel.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            object picture = (object?)n.Picture ?? n.Title;
            if (!ReferenceEquals(picture, pictureShown))
            {
                pictureShown = picture;
                if (n.Picture != null)
                {
                    NowThumb.Background = new ImageBrush(n.Picture) { Stretch = Stretch.UniformToFill };
                    NowThumbIcon.Visibility = Visibility.Collapsed;
                }
                else
                {
                    NowThumb.SetResourceReference(Border.BackgroundProperty, "ControlAltFillColorSecondaryBrush");
                    NowThumbIcon.Visibility = Visibility.Visible;
                }
            }
            long? pos = n.PositionNow();
            bool known = pos != null && n.Duration is > 0;
            NowProgress.Visibility = NowTimes.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
            if (known)
            {
                NowProgress.Value = pos!.Value * 1000.0 / n.Duration!.Value;
                NowPosition.Text = Clock(pos.Value);
                NowDuration.Text = Clock(n.Duration.Value);
            }
        }

        // The website's last answer.
        string host = Uri.TryCreate(config.SiteUrl, UriKind.Absolute, out var u) ? u.Host : config.SiteUrl;
        if (!sharing) Sent("", "Turn Sharing on to show your videos again.", null);
        else if (config.Token.Length == 0) Sent("\uE783", "Enter the website's token below.", "SystemFillColorCriticalBrush");
        else if (w.LastError != null) Sent("\uE783", $"{host}: {w.LastError}", "SystemFillColorCriticalBrush");
        else if (w.LastOk is DateTimeOffset ok) Sent("\uE73E", $"Last sent to {host} {Ago(ok)}", "SystemFillColorSuccessBrush");
        else Sent("", "Start a video in a browser or app", null);
    }

    private void Sent(string glyph, string text, string? brush)
    {
        NowSentIcon.Text = glyph;
        NowSentIcon.Visibility = glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (brush != null) NowSentIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        NowSent.Text = text;
    }

    private static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private static string Ago(DateTimeOffset when)
    {
        double s = (DateTimeOffset.Now - when).TotalSeconds;
        if (s < 10) return "just now";
        if (s < 60) return $"{(int)s} s ago";
        if (s < 3600) return $"{(int)(s / 60)} min ago";
        return $"at {when.LocalDateTime:t}";
    }

    /// <summary>
    /// A readable name for the app id Windows reports: "msedge.exe" → "Microsoft Edge",
    /// "Vivaldi.ABC…" → "Vivaldi", "SpotifyAB.SpotifyMusic_…!Spotify" → "Spotify".
    /// </summary>
    public static string AppName(string id)
    {
        string s = id;
        int bang = s.LastIndexOf('!');
        if (bang >= 0) s = s[(bang + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        // Store apps and browser profiles: "Vivaldi.ABC…", "MSEdge._/C:/…".
        int dot = s.IndexOf('.');
        if (dot > 0) s = s[..dot];
        string known = s.ToLowerInvariant() switch
        {
            "msedge" => "Microsoft Edge",
            "chrome" => "Google Chrome",
            "firefox" or "308046b0af4a39cb" => "Firefox",
            "brave" => "Brave",
            "opera" => "Opera",
            "vlc" => "VLC",
            "microsoft.zunevideo" => "Movies & TV",
            "microsoft.zunemusic" => "Media Player",
            _ => "",
        };
        if (known.Length > 0) return known;
        return s.Length == 0 ? id : s;
    }

    // ---------- Sharing and autostart ----------

    private void OnSharing(object sender, RoutedEventArgs e)
    {
        if (!rendering) app.SetSharing(SharingSwitch.IsChecked == true);
    }

    private void OnAutostart(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        try
        {
            Autostart.Enabled = AutostartSwitch.IsChecked == true;
            Log.Write(Autostart.Enabled ? "Autostart on" : "Autostart off");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't change the autostart: " + ex.Message, "pc-presence");
        }
        Render();
    }

    // ---------- Website ----------

    private void SaveWebsite()
    {
        string url = UrlBox.Text.Trim();
        string token = TokenBox.Password.Trim();
        if (url == config.Site.Url && token == config.Site.Token) return;
        config.Site.Url = url.Length == 0 ? "https://mikubeam.de" : url;
        config.Site.Token = token;
        config.Save();
        app.Watcher.Poke();
    }

    private void OnWebsiteChanged(object sender, RoutedEventArgs e) => SaveWebsite();

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        SaveWebsite();
        TestButton.IsEnabled = false;
        Result(TestIcon, TestResult, "", "Testing…", null);
        try
        {
            if (config.Token.Length == 0) throw new WebsiteException("Enter the token first");
            await Website.TestAsync(config.SiteUrl, config.Token);
            Result(TestIcon, TestResult, "\uE73E", "Website and token work", "SystemFillColorSuccessBrush");
        }
        catch (Exception ex)
        {
            Result(TestIcon, TestResult, "\uE783", Website.Reason(ex), "SystemFillColorCriticalBrush");
        }
        TestButton.IsEnabled = true;
    }

    private static void Result(TextBlock icon, TextBlock text, string glyph, string message, string? brush)
    {
        icon.Text = glyph;
        icon.Visibility = glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (brush != null) icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        text.Text = message;
        text.Visibility = Visibility.Visible;
    }

    // ---------- Apps and hide list ----------

    /// <summary>Every app seen playing something, with a switch; off = in excludeApps.</summary>
    public void ShowApps()
    {
        AppsList.Children.Clear();
        var apps = config.SeenApps.OrderBy(a => config.IsExcluded(a)).ThenBy(AppName, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (apps.Count == 0)
        {
            AppsList.Children.Add(new TextBlock
            {
                Text = "Nothing seen yet. Play something and the app shows up here.",
                Style = (Style)FindResource("Hint"),
            });
            return;
        }
        foreach (string id in apps)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var toggle = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = !config.IsExcluded(id), ToolTip = AppName(id) };
            DockPanel.SetDock(toggle, Dock.Right);
            toggle.Checked += (_, _) => SetApp(id, true);
            toggle.Unchecked += (_, _) => SetApp(id, false);
            row.Children.Add(toggle);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = AppName(id), FontSize = 14 });
            text.Children.Add(new TextBlock { Text = id, Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(text);
            AppsList.Children.Add(row);
        }
    }

    private void SetApp(string id, bool on)
    {
        if (on) config.ExcludeApps.RemoveAll(a => !string.IsNullOrWhiteSpace(a) && id.Contains(a.Trim(), StringComparison.OrdinalIgnoreCase));
        else if (!config.IsExcluded(id)) config.ExcludeApps.Add(id);
        config.Save();
        app.Watcher.Poke();
    }

    /// <summary>Selects the pause time; a value set by hand in config.json gets its own entry.</summary>
    private void ShowPause()
    {
        string value = Math.Max(0, config.PauseSeconds).ToString();
        var item = PauseBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == value);
        if (item == null)
        {
            item = new ComboBoxItem { Content = $"{config.PauseSeconds} seconds", Tag = value };
            PauseBox.Items.Add(item);
        }
        PauseBox.SelectedItem = item;
    }

    private void OnPauseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PauseBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out int seconds)) return;
        if (config.PauseSeconds == seconds) return;
        config.PauseSeconds = seconds;
        config.Save();
        Log.Write(seconds == 0 ? "Paused videos: always shown" : $"Paused videos: shown for {seconds} s");
        app.Watcher.Poke();
    }

    private void OnAds(object sender, RoutedEventArgs e)
    {
        bool on = AdsSwitch.IsChecked == true;
        if (config.DetectAds == on) return;
        config.DetectAds = on;
        config.Save();
        Log.Write(on ? "Ad detection on" : "Ad detection off");
        app.Watcher.Poke();
    }

    private void OnHideChanged(object sender, RoutedEventArgs e)
    {
        var words = HideBox.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (words.SequenceEqual(config.Hide)) return;
        config.Hide = words;
        config.Save();
        app.Watcher.Poke();
    }

    // ---------- About ----------

    private void ShowUpdate()
    {
        string? latest = config.LatestVersion;
        bool newer = latest != null && Updates.Newer(latest, Updates.Installed);
        UpdateCard.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        if (newer) UpdateText.Text = $"Version {latest} is available (you have {Updates.Installed})";
    }

    private async void CheckForUpdate(bool manual)
    {
        ShowUpdate();
        if (!manual && config.LatestCheckedAt is DateTimeOffset at && DateTimeOffset.Now - at < Updates.CheckEvery) return;
        if (manual)
        {
            CheckButton.IsEnabled = false;
            CheckResult.Visibility = Visibility.Visible;
            CheckResult.Text = "Looking on GitHub…";
        }
        try
        {
            string latest = await Updates.LatestAsync();
            config.LatestVersion = latest;
            config.LatestCheckedAt = DateTimeOffset.Now;
            config.Save();
            ShowUpdate();
            if (manual)
            {
                updateFound = Updates.Newer(latest, Updates.Installed);
                CheckResult.Text = updateFound ? $"Version {latest} is available" : "You have the newest version";
                if (updateFound) CheckButton.Content = "Download";
            }
        }
        catch (Exception)
        {
            if (manual) CheckResult.Text = "GitHub not reachable";
        }
        CheckButton.IsEnabled = true;
    }

    private void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (updateFound) Open(Updates.Releases);
        else CheckForUpdate(true);
    }

    private void OnDownload(object sender, RoutedEventArgs e) => Open(Updates.Releases);
    private void OnSource(object sender, RoutedEventArgs e) => Open(Updates.Source);
    private void OnOpenLog(object sender, RoutedEventArgs e) { if (File.Exists(Log.FilePath)) Open(Log.FilePath); }
    private void OnOpenFolder(object sender, RoutedEventArgs e) => Open(Config.Folder);
    private void OnQuit(object sender, RoutedEventArgs e) => app.Quit();

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception) { /* nothing to open with */ }
    }

    // Closing the window keeps the app in the tray; Quit (tray or button) ends it.
    protected override void OnClosing(CancelEventArgs e)
    {
        SaveWebsite();
        OnHideChanged(this, new RoutedEventArgs());
        if (!app.Quitting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
