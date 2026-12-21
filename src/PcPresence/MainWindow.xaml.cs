using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PcPresence;

/// <summary>Compact tabbed window: live status with quick actions, apps &amp; filter chips, and settings.</summary>
public partial class MainWindow : Window
{
    private readonly App app;
    private readonly Config config;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer savedTimer;
    private object? pictureShown;
    private object? lastPictureShown;
    private int lastLogVersion = -1;
    private DateTime lastActiveCheckUtc = DateTime.MinValue;
    private bool refreshingOtherDevice;
    private bool updateFound;
    private bool downloadingUpdate;
    /// <summary>Set while Render sets the switches, so that isn't taken for a change.</summary>
    private bool rendering;

    public MainWindow(App app)
    {
        this.app = app;
        config = app.Config;
        InitializeComponent();
        UrlBox.Text = config.SiteUrl;
        TokenBox.Password = config.Token;
        AdsSwitch.IsChecked = config.DetectAds;
        InitDiscordUi();
        ShowPause();
        ShowHideChips();
        HeaderVersion.Text = "v" + Updates.Installed;
        VersionText.Text = "Version " + Updates.Installed;
        ShowApps();
        ShowUpdate();
        ShowLog();

        savedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        savedTimer.Tick += (_, _) =>
        {
            savedTimer.Stop();
            SavedPill.Visibility = Visibility.Collapsed;
        };

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Render();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                timer.Start();
                Render();
                _ = CheckForUpdateAsync(false);
                _ = PollOtherDeviceAsync(force: true);
            }
            else timer.Stop();
        };
    }

    // ---------- Navigation ----------

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (PanelNow == null || PanelApps == null || PanelDiscord == null || PanelSettings == null) return;
        PanelNow.Visibility = TabNow.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelApps.Visibility = TabApps.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelDiscord.Visibility = TabDiscord.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = TabSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabDiscord.IsChecked == true) RenderDiscord();
        if (TabSettings.IsChecked == true) ShowLog();
    }

    /// <summary>Briefly displays the inline "Saved" pill feedback for ~2 seconds.</summary>
    public void ShowSaved()
    {
        savedTimer.Stop();
        SavedPill.Visibility = Visibility.Visible;
        savedTimer.Start();
    }

    // ---------- Now ----------

    public void Render()
    {
        if (!IsVisible) return;
        var w = app.Watcher;
        var n = w.Now;
        bool sharing = config.Sharing;
        bool snoozed = config.IsSnoozed;
        bool activeSharing = sharing && !snoozed;

        rendering = true;
        SharingSwitch.IsChecked = activeSharing;
        AutostartSwitch.IsChecked = Autostart.Enabled;
        rendering = false;

        if (!sharing)
        {
            SharingHint.Text = "Off: nothing is sent to the website";
            SnoozeButton.Content = "Snooze ▾";
            SnoozeButton.IsEnabled = false;
        }
        else if (snoozed && config.SharingUntil is DateTimeOffset u)
        {
            string timeText = FormatSnoozeUntil(u);
            SharingHint.Text = $"Snoozed until {timeText}";
            SnoozeButton.Content = $"Until {u.LocalDateTime:HH:mm} ▾";
            SnoozeButton.IsEnabled = true;
        }
        else
        {
            SharingHint.Text = "On: the website shows your videos";
            SnoozeButton.Content = "Snooze ▾";
            SnoozeButton.IsEnabled = true;
        }

        AutostartHint.Text = Autostart.Enabled ? "Starts in the tray when you sign in"
            : Autostart.Elsewhere ? "Set up for another copy of pc-presence" : "Off: start it yourself";

        if (!activeSharing || n == null)
        {
            NowVideo.Visibility = NowProgress.Visibility = NowTimes.Visibility = Visibility.Collapsed;
            SpeedBadge.Visibility = LiveBadge.Visibility = HideNowButton.Visibility = Visibility.Collapsed;
            pictureShown = null;

            if (!sharing) NowLabel.Text = "Sharing is off";
            else if (snoozed && config.SharingUntil is DateTimeOffset until) NowLabel.Text = $"Snoozed until {FormatSnoozeUntil(until)}";
            else if (config.Token.Length == 0) NowLabel.Text = "No token yet";
            else NowLabel.Text = "Nothing playing";

            // Hidden-by-rule status line (never sent to the website).
            if (activeSharing && w.Hidden is { } hidden)
            {
                HiddenRow.Visibility = Visibility.Visible;
                HiddenText.Text = $"Hidden by rule: \"{hidden.Rule}\" · {AppName(hidden.App)}";
                HiddenRow.ToolTip = hidden.Title;
                LastWatchedRow.Visibility = Visibility.Collapsed;
            }
            else
            {
                HiddenRow.Visibility = Visibility.Collapsed;
                // Last watched compact row when idle.
                if (activeSharing && w.LastVideo is { } last)
                {
                    LastWatchedRow.Visibility = Visibility.Visible;
                    LastTitle.Text = last.Title;
                    string appName = AppName(last.App);
                    LastMeta.Text = last.Channel.Length > 0 ? $"{last.Channel} · {appName}" : appName;
                    LastAgo.Text = Ago(last.EndedAt);
                    object lp = (object?)last.Picture ?? last.Title;
                    if (!ReferenceEquals(lp, lastPictureShown))
                    {
                        lastPictureShown = lp;
                        if (last.Picture != null)
                        {
                            LastThumb.Background = new ImageBrush(last.Picture) { Stretch = Stretch.UniformToFill };
                            LastThumbIcon.Visibility = Visibility.Collapsed;
                        }
                        else
                        {
                            LastThumb.SetResourceReference(Border.BackgroundProperty, "CardBorderBrush");
                            LastThumbIcon.Visibility = Visibility.Visible;
                        }
                    }
                }
                else
                {
                    LastWatchedRow.Visibility = Visibility.Collapsed;
                }
            }
        }
        else
        {
            HiddenRow.Visibility = LastWatchedRow.Visibility = Visibility.Collapsed;
            NowVideo.Visibility = Visibility.Visible;
            HideNowButton.Visibility = Visibility.Visible;
            string appName = AppName(n.App);
            if (!n.Reported)
            {
                if (n.Playing)
                {
                    int left = n.ShowsInSeconds(config.MinSeconds);
                    NowLabel.Text = left > 0
                        ? $"Seen in {appName} · shows in {left} s"
                        : $"Seen in {appName} · reporting…";
                }
                else
                {
                    NowLabel.Text = $"Seen in {appName} · paused";
                }
            }
            else
            {
                NowLabel.Text = $"{(n.Playing ? "Watching" : "Paused")} · {appName}";
            }

            // Playback speed badge.
            bool showSpeed = Math.Abs(n.Rate - 1.0) > 0.05;
            SpeedBadge.Visibility = showSpeed ? Visibility.Visible : Visibility.Collapsed;
            if (showSpeed) SpeedText.Text = $"{n.Rate:0.##}×";

            // LIVE badge when playing with unknown duration.
            bool isLive = n.Playing && n.Duration is null or <= 0;
            LiveBadge.Visibility = isLive ? Visibility.Visible : Visibility.Collapsed;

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
                    NowThumb.SetResourceReference(Border.BackgroundProperty, "SubtleBgBrush");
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

        // Keep other-device banner updated every ~15 s only while the window is visible.
        if ((DateTime.UtcNow - lastActiveCheckUtc).TotalSeconds >= 15)
            _ = PollOtherDeviceAsync(force: false);

        // Other device active on the website banner (e.g. phone).
        if (!string.IsNullOrWhiteSpace(w.OtherDevice))
        {
            string deviceName = FormatDeviceName(w.OtherDevice);
            bool isPhone = string.Equals(w.OtherDevice, "phone", StringComparison.OrdinalIgnoreCase);
            OtherDeviceIcon.Text = isPhone ? "\uE8EA" : "\uE7F8";
            if (!activeSharing || n == null)
            {
                string state = w.OtherDevicePaused ? " (paused)" : "";
                string detail = string.IsNullOrWhiteSpace(w.OtherDeviceTitle) ? "" : $" · {w.OtherDeviceTitle}";
                OtherDeviceText.Text = $"{deviceName} is currently shown on the website{detail}{state}";
            }
            else
            {
                string state = w.OtherDevicePaused ? "paused" : "active";
                OtherDeviceText.Text = $"{deviceName} has priority on the website ({state})";
            }
            OtherDeviceBanner.ToolTip = string.IsNullOrWhiteSpace(w.OtherDeviceTitle) ? null : w.OtherDeviceTitle;
            OtherDeviceBanner.Visibility = Visibility.Visible;
        }
        else
        {
            OtherDeviceBanner.Visibility = Visibility.Collapsed;
        }

        // The website's last answer (plus retry countdown when in backoff).
        string host = Uri.TryCreate(config.SiteUrl, UriKind.Absolute, out var uHost) ? uHost.Host : config.SiteUrl;
        if (!sharing) Sent("", "Turn Sharing on to show your videos again.", null);
        else if (snoozed && config.SharingUntil is DateTimeOffset su) Sent("\uE769", $"Paused temporarily until {FormatSnoozeUntil(su)}.", "StatusWarnBrush");
        else if (config.Token.Length == 0) Sent("\uE783", "Enter the website's token in Settings.", "StatusErrorBrush");
        else if (w.LastError != null)
        {
            string retry = "";
            if (w.NextRetryAt is DateTimeOffset retryAt)
            {
                int secs = (int)Math.Ceiling((retryAt - DateTimeOffset.Now).TotalSeconds);
                if (secs > 0) retry = $" (retry in {secs} s)";
            }
            Sent("\uE783", $"{host}: {w.LastError}{retry}", "StatusErrorBrush");
        }
        else if (w.LastOk is DateTimeOffset ok) Sent("\uE73E", $"Last sent to {host} {Ago(ok)}", "StatusOkBrush");
        else Sent("", "Start a video in a browser or app", null);

        // Keep Recent activity log and Discord fallback fresh while visible.
        if (TabDiscord.IsChecked == true) RenderDiscord();
        if (TabSettings.IsChecked == true && Log.Version != lastLogVersion)
            ShowLog();
    }

    // ---------- Discord Fallback ----------

    private void InitDiscordUi()
    {
        var d = config.Discord;
        rendering = true;
        string mode = d.NormalizedMode;
        var modeItem = DiscordModeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == mode);
        DiscordModeBox.SelectedItem = modeItem ?? DiscordModeBox.Items[0];
        DiscordMusicSwitch.IsChecked = d.Enabled.Music;
        DiscordWatchingSwitch.IsChecked = d.Enabled.Watching;
        DiscordGamesSwitch.IsChecked = d.Enabled.Games;
        DiscordSpotifySwitch.IsChecked = d.SpotifyStepAside;
        DiscordClientIdBox.Text = d.ClientId;
        DiscordWatchIdBox.Text = d.WatchingClientId;
        DiscordBotTokenBox.Password = d.BotToken;
        DiscordUserIdBox.Text = d.UserId;
        rendering = false;
    }

    private void RenderDiscord()
    {
        var df = app.DiscordFallback;
        DiscordStatusPillText.Text = df.StatusSummary;
        string pillBg = df.IsActive ? "MikuAccentContainerBrush" : "BadgeNeutralBgBrush";
        string pillFg = df.IsActive ? "MikuOnAccentContainerBrush"
            : df.LastError != null ? "StatusErrorBrush"
            : "BadgeNeutralTextBrush";
        DiscordStatusPill.SetResourceReference(Border.BackgroundProperty, pillBg);
        DiscordStatusPillText.SetResourceReference(TextBlock.ForegroundProperty, pillFg);

        string leaderLabel = df.CurrentLeader switch
        {
            "primary" => "discord-presence",
            "pc" => "pc-presence (this PC)",
            "phone" => "phone-presence",
            _ => "none",
        };
        string pipeText = df.DiscordPipeAvailable ? "Discord open" : "Discord closed";
        DiscordLeaderText.Text = $"Leader: {leaderLabel} · {pipeText}";

        string musicText = df.CurrentTrack != null ? $"{df.CurrentTrack.Artist} – {df.CurrentTrack.Name}" : "idle";
        string watchText = df.CurrentVideo != null ? df.CurrentVideo.Title : "idle";
        string gamesText = df.CurrentGames.Count > 0 ? string.Join(", ", df.CurrentGames.Select(g => g.Name)) : "idle";
        DiscordLiveSummary.Text = $"Music: {musicText}\nVideo: {watchText}\nGames: {gamesText}";
    }

    private void OnDiscordModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || DiscordModeBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (config.Discord.Mode == tag) return;
        config.Discord.Mode = tag;
        config.Save();
        app.DiscordFallback.Poke();
        ShowSaved();
        RenderDiscord();
    }

    private void OnDiscordOptionChanged(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        var d = config.Discord;
        d.Enabled.Music = DiscordMusicSwitch.IsChecked == true;
        d.Enabled.Watching = DiscordWatchingSwitch.IsChecked == true;
        d.Enabled.Games = DiscordGamesSwitch.IsChecked == true;
        d.SpotifyStepAside = DiscordSpotifySwitch.IsChecked == true;
        config.Save();
        app.DiscordFallback.Poke();
        ShowSaved();
    }

    private void SaveDiscordCreds()
    {
        var d = config.Discord;
        string cId = DiscordClientIdBox.Text.Trim();
        string wId = DiscordWatchIdBox.Text.Trim();
        string bot = DiscordBotTokenBox.Password.Trim();
        string uid = DiscordUserIdBox.Text.Trim();
        if (cId == d.ClientId && wId == d.WatchingClientId && bot == d.BotToken && uid == d.UserId) return;
        d.ClientId = cId;
        d.WatchingClientId = wId;
        d.BotToken = bot;
        d.UserId = uid;
        config.Save();
        app.DiscordFallback.Poke();
        ShowSaved();
    }

    private void OnDiscordCredsChanged(object sender, RoutedEventArgs e) => SaveDiscordCreds();

    private async void OnTestDiscord(object sender, RoutedEventArgs e)
    {
        SaveDiscordCreds();
        DiscordTestButton.IsEnabled = false;
        Result(DiscordTestIcon, DiscordTestResult, "", "Testing…", null);
        try
        {
            var d = config.Discord;
            var res = await DiscordSiteClient.TestDiscordAsync(d.ClientId, d.WatchingClientId, d.BotToken);
            string msg = $"Bot: {res.BotUsername} · Music: {res.MusicAppName}";
            if (res.WatchingAppName != null) msg += $" · Watch: {res.WatchingAppName}";
            Result(DiscordTestIcon, DiscordTestResult, "\uE73E", msg, "StatusOkBrush");
        }
        catch (Exception ex)
        {
            Result(DiscordTestIcon, DiscordTestResult, "\uE783", Website.Reason(ex), "StatusErrorBrush");
        }
        DiscordTestButton.IsEnabled = true;
    }

    private async System.Threading.Tasks.Task PollOtherDeviceAsync(bool force)
    {
        if (refreshingOtherDevice || !IsVisible) return;
        if (!force && (DateTime.UtcNow - lastActiveCheckUtc).TotalSeconds < 15) return;
        refreshingOtherDevice = true;
        lastActiveCheckUtc = DateTime.UtcNow;
        try
        {
            await app.Watcher.RefreshActiveDeviceAsync();
        }
        finally
        {
            refreshingOtherDevice = false;
        }
    }

    private static string FormatDeviceName(string device) => device.Trim().ToLowerInvariant() switch
    {
        "phone" => "Phone",
        "pc" => "PC",
        "" => "Another device",
        var s => char.ToUpper(s[0]) + s[1..],
    };

    private static string FormatSnoozeUntil(DateTimeOffset until)
    {
        var local = until.LocalDateTime;
        return local.Date == DateTime.Today ? $"{local:HH:mm}" : $"{local:HH:mm} (tomorrow)";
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

    /// <summary>Readable name for the app id Windows reports.</summary>
    public static string AppName(string id) => AppIconHelper.AppName(id);

    // ---------- Sharing, Snooze, Quick-Hide, Autostart ----------

    private void OnSharing(object sender, RoutedEventArgs e)
    {
        if (!rendering) app.SetSharing(SharingSwitch.IsChecked == true);
    }

    private void OnSnoozeClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SnoozeButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(MakeSnoozeMenuItem("30 minutes", () => DateTimeOffset.Now.AddMinutes(30)));
        menu.Items.Add(MakeSnoozeMenuItem("1 hour", () => DateTimeOffset.Now.AddHours(1)));
        menu.Items.Add(MakeSnoozeMenuItem("2 hours", () => DateTimeOffset.Now.AddHours(2)));
        menu.Items.Add(MakeSnoozeMenuItem("Until tomorrow", () => new DateTimeOffset(DateTime.Today.AddDays(1))));
        if (config.IsSnoozed)
        {
            menu.Items.Add(new Separator());
            var resume = new MenuItem { Header = "Resume now", FontWeight = FontWeights.SemiBold };
            resume.Click += (_, _) => app.ResumeNow();
            menu.Items.Add(resume);
        }
        menu.IsOpen = true;
    }

    private MenuItem MakeSnoozeMenuItem(string label, Func<DateTimeOffset> untilFactory)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => app.Snooze(untilFactory());
        return item;
    }

    private void OnHideNowClick(object sender, RoutedEventArgs e)
    {
        var n = app.Watcher.Now;
        if (n == null) return;

        var menu = new ContextMenu { PlacementTarget = HideNowButton, Placement = PlacementMode.Bottom };
        var hideTitle = new MenuItem { Header = "Hide this title", ToolTip = n.Title };
        hideTitle.Click += (_, _) => app.AddHideRule(n.Title);
        menu.Items.Add(hideTitle);

        bool hasChannel = !string.IsNullOrWhiteSpace(n.Channel);
        var hideChannel = new MenuItem
        {
            Header = "Hide this channel",
            IsEnabled = hasChannel,
            ToolTip = hasChannel ? n.Channel : "No channel reported",
        };
        hideChannel.Click += (_, _) => app.AddHideRule(n.Channel);
        menu.Items.Add(hideChannel);

        menu.IsOpen = true;
    }

    private void OnAutostart(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        try
        {
            Autostart.Enabled = AutostartSwitch.IsChecked == true;
            Log.Write(Autostart.Enabled ? "Autostart on" : "Autostart off");
            ShowSaved();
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
        string normalizedUrl = url.Length == 0 ? "https://mikubeam.de" : url;
        if (normalizedUrl == config.Site.Url && token == config.Site.Token) return;
        config.Site.Url = normalizedUrl;
        config.Site.Token = token;
        config.Save();
        app.Watcher.Poke();
        app.DiscordFallback.Poke();
        ShowSaved();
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
            Result(TestIcon, TestResult, "\uE73E", "Website and token work", "StatusOkBrush");
        }
        catch (Exception ex)
        {
            Result(TestIcon, TestResult, "\uE783", Website.Reason(ex), "StatusErrorBrush");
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

    // ---------- Apps and Hide chips ----------

    /// <summary>Every app seen playing something, with icon, readable name, and toggle switch.</summary>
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
        for (int i = 0; i < apps.Count; i++)
        {
            string id = apps[i];
            if (i > 0)
            {
                AppsList.Children.Add(new Border { Style = (Style)FindResource("CardDivider"), Margin = new Thickness(0, 6, 0, 6) });
            }
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = id };
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("Switch"),
                IsChecked = !config.IsExcluded(id),
                ToolTip = AppName(id),
                Margin = new Thickness(8, 0, 0, 0),
            };
            DockPanel.SetDock(toggle, Dock.Right);
            toggle.Checked += (_, _) => SetApp(id, true);
            toggle.Unchecked += (_, _) => SetApp(id, false);
            row.Children.Add(toggle);

            // Real executable icon (24×24) or clean fallback glyph.
            var iconHost = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            iconHost.SetResourceReference(Border.BackgroundProperty, "SubtleBgBrush");
            var exeIcon = AppIconHelper.GetIcon(id);
            if (exeIcon != null)
            {
                iconHost.Child = new Image
                {
                    Source = exeIcon,
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                RenderOptions.SetBitmapScalingMode(iconHost.Child, BitmapScalingMode.HighQuality);
            }
            else
            {
                var glyph = new TextBlock
                {
                    Text = "\uECAA",
                    FontFamily = (FontFamily)FindResource("IconFont"),
                    FontSize = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                iconHost.Child = glyph;
            }
            DockPanel.SetDock(iconHost, Dock.Left);
            row.Children.Add(iconHost);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameBlock = new TextBlock
            {
                Text = AppName(id),
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var idBlock = new TextBlock
            {
                Text = id,
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            idBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            text.Children.Add(nameBlock);
            text.Children.Add(idBlock);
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
        ShowSaved();
    }

    /// <summary>Rebuilds the WrapPanel of removable pill chips from config.Hide.</summary>
    public void ShowHideChips()
    {
        HideChips.Children.Clear();
        var items = config.Hide.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).ToList();
        HideEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (string rule in items)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 3, 6, 3),
                Margin = new Thickness(0, 0, 6, 6),
            };
            chip.SetResourceReference(Border.BackgroundProperty, "ChipBgBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "ChipBorderBrush");

            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var label = new TextBlock
            {
                Text = rule,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 280,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "ChipTextBrush");
            panel.Children.Add(label);

            var remove = new Button
            {
                Content = "×",
                Style = (Style)FindResource("ChipRemoveButton"),
                ToolTip = $"Remove \"{rule}\"",
            };
            string captured = rule;
            remove.Click += (_, _) => RemoveHideRule(captured);
            panel.Children.Add(remove);

            chip.Child = panel;
            HideChips.Children.Add(chip);
        }
    }

    private void AddHideFromInput()
    {
        string text = HideInput.Text.Trim();
        if (text.Length == 0) return;
        bool added = app.AddHideRule(text);
        HideInput.Clear();
        if (!added) ShowHideChips();
    }

    private void RemoveHideRule(string rule)
    {
        int removed = config.Hide.RemoveAll(h => string.Equals(h.Trim(), rule, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;
        config.Save();
        Log.Write($"Removed hide rule: {rule}");
        app.Watcher.Poke();
        ShowHideChips();
        ShowSaved();
    }

    private void OnAddHideClick(object sender, RoutedEventArgs e) => AddHideFromInput();

    private void OnHideInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddHideFromInput();
            e.Handled = true;
        }
    }

    private void OnHideInputTextChanged(object sender, TextChangedEventArgs e)
    {
        HidePlaceholder.Visibility = HideInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        ShowSaved();
    }

    private void OnAds(object sender, RoutedEventArgs e)
    {
        bool on = AdsSwitch.IsChecked == true;
        if (config.DetectAds == on) return;
        config.DetectAds = on;
        config.Save();
        Log.Write(on ? "Ad detection on" : "Ad detection off");
        app.Watcher.Poke();
        ShowSaved();
    }

    // ---------- Recent activity log ----------

    private void ShowLog()
    {
        lastLogVersion = Log.Version;
        LogList.Children.Clear();
        var entries = Log.Recent();
        if (entries.Length == 0)
        {
            LogList.Children.Add(new TextBlock
            {
                Text = "No activity yet.",
                Style = (Style)FindResource("Hint"),
            });
            return;
        }
        foreach (var entry in entries)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1.5, 0, 1.5) };
            var time = new TextBlock
            {
                Text = entry.Time.ToString("HH:mm:ss"),
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            time.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            DockPanel.SetDock(time, Dock.Left);
            row.Children.Add(time);

            var msg = new TextBlock
            {
                Text = entry.Message,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            msg.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            row.Children.Add(msg);
            LogList.Children.Add(row);
        }
    }

    // ---------- Updates & About ----------

    public void ShowUpdate()
    {
        string? latest = app.LatestRelease?.Version ?? config.LatestVersion;
        bool newer = latest != null && Updates.Newer(latest, Updates.Installed);
        updateFound = newer;
        UpdateCard.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        if (newer)
        {
            UpdateText.Text = $"Version {latest} is available (you have {Updates.Installed})";
            if (!downloadingUpdate)
            {
                UpdateButton.Content = app.LatestRelease?.AssetUrl != null ? "Update" : "Download";
                CheckButton.Content = app.LatestRelease?.AssetUrl != null ? "Update" : "Download";
            }
        }
        else if (!downloadingUpdate)
        {
            CheckButton.Content = "Check for update";
        }
    }

    private async System.Threading.Tasks.Task CheckForUpdateAsync(bool manual)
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
            var release = await app.CheckForUpdateAsync(manual);
            ShowUpdate();
            if (manual && release != null)
            {
                bool newer = Updates.Newer(release.Version, Updates.Installed);
                CheckResult.Text = newer ? $"Version {release.Version} is available" : "You have the newest version";
            }
        }
        catch (Exception)
        {
            if (manual) CheckResult.Text = "GitHub not reachable";
        }
        if (!downloadingUpdate) CheckButton.IsEnabled = true;
    }

    private async System.Threading.Tasks.Task StartUpdateAsync()
    {
        if (downloadingUpdate) return;
        string? assetUrl = app.LatestRelease?.AssetUrl;

        // Fetch release info once if we only knew the version string from config.json.
        if (string.IsNullOrEmpty(assetUrl))
        {
            try
            {
                var info = await Updates.LatestReleaseAsync();
                assetUrl = info.AssetUrl;
            }
            catch (Exception) { }
        }

        if (string.IsNullOrEmpty(assetUrl))
        {
            Open(Updates.Releases);
            return;
        }

        downloadingUpdate = true;
        UpdateButton.IsEnabled = false;
        CheckButton.IsEnabled = false;
        UpdateButton.Content = "Downloading…";
        CheckResult.Visibility = Visibility.Visible;
        CheckResult.Text = "Downloading update…";

        bool started = await Updates.DownloadAndInstallAsync(
            assetUrl,
            reopenTray: !IsVisible,
            onProgress: pct => Dispatcher.BeginInvoke(() =>
            {
                UpdateButton.Content = $"{pct}%";
                CheckResult.Text = $"Downloading update… {pct}%";
            }));

        if (started)
        {
            UpdateButton.Content = "Restarting…";
            CheckResult.Text = "Installing update and restarting…";
            app.Quit();
            return;
        }

        // Fallback to browser download page.
        downloadingUpdate = false;
        UpdateButton.IsEnabled = true;
        CheckButton.IsEnabled = true;
        UpdateButton.Content = "Download";
        CheckResult.Text = "Auto-update failed — opening GitHub Releases…";
        Open(Updates.Releases);
    }

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (updateFound) await StartUpdateAsync();
        else await CheckForUpdateAsync(true);
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await StartUpdateAsync();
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
        if (!app.Quitting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
