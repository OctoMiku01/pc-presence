using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace PcPresence;

/// <summary>What the window and the tray show: the followed video, or null.</summary>
public sealed class NowState
{
    public string App = "", Title = "", Channel = "";
    public bool Playing;
    /// <summary>The website shows it (else it counts down to minSeconds).</summary>
    public bool Reported;
    public long? Position, Duration;
    public double Rate = 1;
    public DateTime FirstSeen;
    public DateTime SampledAt;
    public BitmapSource? Picture;

    /// <summary>Seconds left until the video is reported to the website.</summary>
    public int ShowsInSeconds(int minSeconds)
        => Math.Max(0, (int)Math.Ceiling(minSeconds - (DateTime.UtcNow - FirstSeen).TotalSeconds));

    /// <summary>Where the video is now, counting on from the sample while it plays.</summary>
    public long? PositionNow()
    {
        if (Position == null) return null;
        double pos = Position.Value + (Playing ? (DateTime.UtcNow - SampledAt).TotalMilliseconds * Rate : 0);
        return (long)(Duration is long d ? Math.Min(pos, d) : pos);
    }
}

/// <summary>Compact record of the most recently reported video after it stopped.</summary>
public sealed class LastVideoInfo
{
    public string App = "", Title = "", Channel = "";
    public DateTimeOffset EndedAt;
    public BitmapSource? Picture;
}

/// <summary>
/// Looks every 5 seconds and tells the website: once a video has played minSeconds, then every
/// minute, and right away when it is paused, plays again, jumps (seeking) or stops. Uses staggered
/// retry backoff (10 s → 30 s → 60 s → 120 s → 300 s) when the website cannot be reached.
/// </summary>
public sealed class Watcher
{
    private static readonly int[] BackoffSeconds = { 10, 30, 60, 120, 300 };

    private sealed class Video
    {
        public string Key = "", App = "", Title = "", Channel = "";
        public long Start;
        public DateTime FirstSeen, LastPlaying, LastSeen;
        public Thumbnail? Thumb;
        public int ThumbTries;
        public string? ThumbHash;
        public bool SentPlaying;
        public long? SentPosition, Duration;
        public double SentRate = 1;
    }

    private readonly Config config;
    private readonly MediaReader reader = new();
    private readonly SemaphoreSlim wake = new(0);
    private readonly object backoffLock = new();
    private Video? video;
    private bool reported;
    private DateTime lastSent = DateTime.MinValue;
    private int failureCount;
    private DateTime nextRetryAtUtc = DateTime.MinValue;

    public NowState? Now { get; private set; }
    public LastVideoInfo? LastVideo { get; private set; }
    public HiddenInfo? Hidden { get; private set; }
    public string? OtherDevice { get; private set; }
    public string? OtherDeviceTitle { get; private set; }
    public bool OtherDevicePaused { get; private set; }
    public DateTimeOffset? LastOk { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? NextRetryAt { get; private set; }
    public bool Running { get; private set; }

    /// <summary>Something changed (raised on a background thread).</summary>
    public event Action? Changed;
    /// <summary>An app was seen for the first time.</summary>
    public event Action? AppsChanged;

    public Watcher(Config config) => this.config = config;

    /// <summary>Looks again right away (Sharing or settings changed), and resets retry backoff.</summary>
    public void Poke()
    {
        ResetBackoff();
        wake.Release();
    }

    private void ResetBackoff()
    {
        lock (backoffLock)
        {
            failureCount = 0;
            nextRetryAtUtc = DateTime.MinValue;
            NextRetryAt = null;
        }
    }

    private bool InBackoff(DateTime nowUtc)
    {
        lock (backoffLock)
        {
            return nowUtc < nextRetryAtUtc;
        }
    }

    private void RecordFailure()
    {
        lock (backoffLock)
        {
            int delay = BackoffSeconds[Math.Min(failureCount, BackoffSeconds.Length - 1)];
            failureCount++;
            nextRetryAtUtc = DateTime.UtcNow.AddSeconds(delay);
            NextRetryAt = DateTimeOffset.Now.AddSeconds(delay);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        Log.Write($"Started (device {config.Device}, {config.SiteUrl})");
        Running = true;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await TickAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Write($"Error: {e.Message}");
            }
            Changed?.Invoke();
            try
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
        Running = false;
    }

    /// <summary>Clears the row on the website (when quitting).</summary>
    public async Task StopAsync()
    {
        if (!reported) return;
        SaveLastVideo();
        try
        {
            await SendAsync(null).ConfigureAwait(false);
            Log.Write("Stopped (quit)");
        }
        catch (Exception e)
        {
            Log.Write($"Error on quit: {e.Message}");
        }
        reported = false;
    }

    private void SaveLastVideo()
    {
        if (video == null || !reported) return;
        LastVideo = new LastVideoInfo
        {
            App = video.App,
            Title = video.Title,
            Channel = video.Channel,
            EndedAt = DateTimeOffset.Now,
            Picture = video.Thumb?.Picture,
        };
    }

    private async Task TickAsync()
    {
        // Auto-clear snooze once its deadline passes.
        if (config.SharingUntil is DateTimeOffset until && until <= DateTimeOffset.Now)
        {
            config.SharingUntil = null;
            config.Save();
            ResetBackoff();
            Log.Write("Snooze ended, sharing resumed");
        }

        var now = DateTime.UtcNow;

        if (!config.IsEffectivelySharing || config.Token.Length == 0)
        {
            if (reported && !InBackoff(now))
            {
                SaveLastVideo();
                await SendAsync(null).ConfigureAwait(false);
                reported = false;
                Log.Write(!config.Sharing ? "Stopped (sharing off)"
                    : !config.IsEffectivelySharing ? "Stopped (snoozed)"
                    : "Stopped (no token)");
            }
            if (!reported)
            {
                video = null;
                Now = null;
            }
            else
            {
                // Still waiting to clear the row on the website after backoff.
                Now = null;
            }
            Hidden = null;
            return;
        }

        var m = await reader.CurrentAsync(config).ConfigureAwait(false);
        if (reader.SeenChanged)
        {
            reader.SeenChanged = false;
            config.Save();
            AppsChanged?.Invoke();
        }
        now = DateTime.UtcNow;

        // Put on the hide list or its app switched off: gone from the website right away.
        if (video != null && (config.IsHidden(video.Title, video.Channel) || config.IsExcluded(video.App)))
        {
            if (reported)
            {
                if (!InBackoff(now))
                {
                    await SendAsync(null).ConfigureAwait(false);
                    Log.Write($"Stopped (hidden): {video.Title}");
                    video = null;
                    reported = false;
                }
            }
            else
            {
                video = null;
            }
        }

        // An ad in the middle of a video keeps the video going (its position counts on); with
        // nothing before it, it is ignored.
        bool ad = m is { Short: true };
        if (ad)
        {
            m = video == null ? null : new Media
            {
                App = video.App, Title = video.Title, Channel = video.Channel, Playing = true, Duration = video.Duration,
                Position = video.SentPosition is long p ? p + (long)((now - lastSent).TotalMilliseconds * video.SentRate) : null,
            };
        }

        string? key = m?.Key;
        if (m != null && (video == null || video.Key != key))
        {
            if (m.Playing)
            {
                ResetBackoff();
                if (reported)
                {
                    SaveLastVideo();
                    await SendAsync(null).ConfigureAwait(false);
                    reported = false;
                    Log.Write("Stopped (other video)");
                }
                video = new Video
                {
                    Key = key!, App = m.App, Title = m.Title, Channel = m.Channel,
                    Start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), FirstSeen = now, LastPlaying = now, LastSeen = now,
                };
            }
        }
        else if (m != null && video != null && video.Key == key)
        {
            video.LastSeen = now;
            if (m.Playing) video.LastPlaying = now;
        }

        // Stopped: gone from the media controls for a minute (tab closed, PC locked; another
        // video only counts once it plays), or paused for longer than pauseSeconds (0 = no limit).
        bool gone = m == null || video?.Key != key;
        if (video != null && (gone
                ? (now - video.LastSeen).TotalSeconds > Config.GoneSeconds
                : !m!.Playing && config.PauseSeconds > 0 && (now - video.LastPlaying).TotalSeconds > config.PauseSeconds))
        {
            if (reported)
            {
                if (!InBackoff(now))
                {
                    SaveLastVideo();
                    await SendAsync(null).ConfigureAwait(false);
                    Log.Write($"Stopped: {video.Title}");
                    video = null;
                    reported = false;
                }
            }
            else
            {
                video = null;
            }
        }

        bool same = video != null && m != null && video.Key == key;
        // The picture, as soon as the app has one (some send it a moment after the title).
        if (same && video!.Thumb == null && video.ThumbTries < 4 && m!.Props != null)
        {
            video.ThumbTries++;
            try { video.Thumb = await MediaReader.ThumbnailAsync(m.Props).ConfigureAwait(false); }
            catch (Exception e) { Log.Write($"Thumbnail: {e.Message}"); }
        }

        // Report the video once it has played long enough; after that every minute while it
        // plays, and right away when it is paused, plays again or jumps (seeking).
        bool send = false;
        if (!InBackoff(now))
        {
            if (same && !reported)
            {
                send = m!.Playing && (now - video!.FirstSeen).TotalSeconds >= config.MinSeconds;
            }
            else if (same)
            {
                if (m!.Playing != video!.SentPlaying) send = true;
                // Paused too: the website drops a row it hasn't heard of for 3 minutes.
                else if ((now - lastSent).TotalSeconds >= 60) send = true;
                else if (!ad && m.Position is long pos && video.SentPosition is long sentPos)
                {
                    double expected = sentPos + (m.Playing ? (now - lastSent).TotalMilliseconds * video.SentRate : 0);
                    if (Math.Abs(pos - expected) > 4000) send = true;
                }
            }
        }

        if (send)
        {
            var item = new JsonObject
            {
                ["title"] = video!.Title,
                ["channel"] = video.Channel,
                ["start"] = video.Start,
                ["paused"] = !m!.Playing,
            };
            if (m.Position is long position && m.Duration is long duration)
            {
                item["position"] = position;
                item["duration"] = duration;
            }
            // The thumbnail goes along once; afterwards its hash is enough.
            if (video.ThumbHash != null) item["thumbHash"] = video.ThumbHash;
            else if (video.Thumb != null) item["thumb"] = video.Thumb.Base64;
            string? hash = await SendAsync(item).ConfigureAwait(false);
            if (hash != null) video.ThumbHash = hash;
            if (!reported) Log.Write($"Watching: {video.Title} ({video.Channel})");
            reported = true;
            lastSent = now;
            video.SentPlaying = m.Playing;
            video.SentPosition = m.Position;
            video.SentRate = m.Rate;
            if (m.Duration != null) video.Duration = m.Duration;
        }

        // For the window and the tray.
        if (video == null)
        {
            Now = null;
        }
        else if (same)
        {
            Now = new NowState
            {
                App = video.App,
                Title = video.Title,
                Channel = video.Channel,
                Playing = m!.Playing,
                Reported = reported,
                Position = m.Position,
                Duration = m.Duration,
                Rate = m.Rate,
                FirstSeen = video.FirstSeen,
                SampledAt = now,
                Picture = video.Thumb?.Picture,
            };
        }
        else if (Now != null)
        {
            Now.Reported = reported;
        }

        Hidden = Now == null ? reader.LastHidden : null;
    }

    /// <summary>Queries GET /api/watching-now to check if another device is currently displayed on the website.</summary>
    public async Task RefreshActiveDeviceAsync()
    {
        if (config.Token.Length == 0)
        {
            if (UpdateOtherDevice(null, null, false, replaceTitle: true))
                Changed?.Invoke();
            return;
        }
        try
        {
            var active = await Website.GetActiveAsync(config.SiteUrl, config.Token).ConfigureAwait(false);
            if (UpdateOtherDevice(active?.Device, active?.Title, active?.Paused ?? false, replaceTitle: true))
                Changed?.Invoke();
        }
        catch (Exception)
        {
            // Informational banner only: do not affect LastError or retry backoff.
        }
    }

    private bool UpdateOtherDevice(string? activeDevice, string? title, bool paused, bool replaceTitle)
    {
        string? nextDevice = null;
        string? nextTitle = null;
        bool nextPaused = false;

        if (!string.IsNullOrWhiteSpace(activeDevice)
            && !string.Equals(activeDevice.Trim(), config.Device, StringComparison.OrdinalIgnoreCase))
        {
            nextDevice = activeDevice.Trim();
            nextPaused = paused;
            if (replaceTitle)
                nextTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            else if (string.Equals(OtherDevice, nextDevice, StringComparison.OrdinalIgnoreCase))
                nextTitle = OtherDeviceTitle;
        }

        bool changed = !string.Equals(OtherDevice, nextDevice, StringComparison.Ordinal)
            || !string.Equals(OtherDeviceTitle, nextTitle, StringComparison.Ordinal)
            || OtherDevicePaused != nextPaused;

        OtherDevice = nextDevice;
        OtherDeviceTitle = nextTitle;
        OtherDevicePaused = nextPaused;
        return changed;
    }

    private async Task<string?> SendAsync(JsonObject? item)
    {
        try
        {
            var result = await Website.SendAsync(config.SiteUrl, config.Token, config.Device, item).ConfigureAwait(false);
            LastOk = DateTimeOffset.Now;
            LastError = null;
            ResetBackoff();
            if (result.HasActiveDevice)
                UpdateOtherDevice(result.ActiveDevice, null, result.ActivePaused ?? false, replaceTitle: false);
            return result.Thumb;
        }
        catch (Exception e)
        {
            LastError = Website.Reason(e);
            RecordFailure();
            throw;
        }
    }
}
