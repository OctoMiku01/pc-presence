using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace PcPresence;

/// <summary>What one media session plays right now.</summary>
public sealed class Media
{
    public string App = "";
    public string Title = "";
    public string Channel = "";
    public bool Playing;
    /// <summary>Shorter than minDuration, or a YouTube ad: left out.</summary>
    public bool Short;
    /// <summary>ms into the video and its length; null when unknown (live streams).</summary>
    public long? Position;
    public long? Duration;
    public double Rate = 1;
    public GlobalSystemMediaTransportControlsSessionMediaProperties? Props;
    public string Key => Title + "\n" + Channel;
}

/// <summary>A playing session skipped because of a Hide word or Block regex rule.</summary>
public sealed record HiddenInfo(string Rule, string Title, string App);

/// <summary>A thumbnail: base64 JPEG for the website and the picture for the window.</summary>
public sealed record Thumbnail(string Base64, BitmapSource Picture);

/// <summary>
/// Reads Windows' media controls – the same source as the volume overlay and the lock screen – so it
/// sees videos in any browser and in apps.
/// </summary>
public sealed class MediaReader
{
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private readonly NetflixReader netflix = new();

    /// <summary>Set when an app was seen for the first time (the window's app list changes).</summary>
    public bool SeenChanged;
    /// <summary>The playing session skipped by a Hide/Block rule on the most recent scan (never sent).</summary>
    public HiddenInfo? LastHidden { get; private set; }

    private static async Task<T> Wait<T>(Windows.Foundation.IAsyncOperation<T> operation)
    {
        var task = operation.AsTask();
        if (await Task.WhenAny(task, Task.Delay(5000)).ConfigureAwait(false) != task)
            throw new TimeoutException("Windows media controls did not answer");
        return await task.ConfigureAwait(false);
    }

    /// <summary>
    /// The session playing right now (the one Windows shows in its overlay first), else a paused one,
    /// else null. Something shorter than minDuration (YouTube reports its ads as the video, Shorts)
    /// comes back as Short when nothing else plays.
    /// </summary>
    public async Task<Media?> CurrentAsync(Config config)
    {
        manager ??= await Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync()).ConfigureAwait(false);
        var sessions = manager.GetSessions();
        var current = manager.GetCurrentSession();
        var ordered = sessions.Where(s => current != null && s.SourceAppUserModelId == current.SourceAppUserModelId)
            .Concat(sessions.Where(s => current == null || s.SourceAppUserModelId != current.SourceAppUserModelId));
        Media? paused = null, shortOne = null;
        HiddenInfo? hiddenPlaying = null;
        string[]? windows = null;
        bool netflixSeen = false;
        foreach (var s in ordered)
        {
            var props = await Wait(s.TryGetMediaPropertiesAsync()).ConfigureAwait(false);
            string title = (props?.Title ?? "").Trim();
            if (title.Length == 0) continue;
            string channel = (props!.Artist ?? "").Trim();
            string app = s.SourceAppUserModelId ?? "";
            if (NetflixReader.Applies(title))
            {
                netflixSeen = true;
                if (netflix.Current() is var (show, episode))
                {
                    title = show;
                    channel = episode.Length > 0 ? episode : NetflixReader.Name;
                }
            }
            else if (PlayerTitleReader.Applies(title))
            {
                windows ??= WindowTitles();
                if (PlayerTitleReader.Extract(title, windows) is var (show, service))
                {
                    title = show;
                    if (channel.Length == 0 || string.Equals(channel, service, StringComparison.OrdinalIgnoreCase))
                        channel = service;
                }
            }
            if (config.AddSeen(app)) SeenChanged = true;
            if (config.IsExcluded(app)) continue;
            var info = s.GetPlaybackInfo();
            bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (config.MatchHiddenRule(title, channel) is string rule)
            {
                if (playing && hiddenPlaying == null)
                    hiddenPlaying = new HiddenInfo(rule, title, app);
                continue;
            }
            var timeline = s.GetTimelineProperties();
            double length = (timeline.EndTime - timeline.StartTime).TotalSeconds;
            bool ad = false;
            if (playing && config.DetectAds)
            {
                windows ??= WindowTitles();
                ad = IsYouTubeAd(title, windows);
            }
            if ((length > 0 && length < config.MinDuration) || ad)
            {
                if (playing && shortOne == null) shortOne = new Media { Short = true, Playing = true };
                continue;
            }
            var media = new Media { App = app, Title = title, Channel = channel, Playing = playing, Props = props };
            if (info.PlaybackRate is double rate && rate > 0) media.Rate = rate;
            // Where the video is: Windows keeps the position of the last update (by the browser or
            // app) and when that was; while playing, the time since is added.
            if (length > 0)
            {
                double position = timeline.Position.TotalMilliseconds;
                if (playing && timeline.LastUpdatedTime.Year > 2000)
                    position += (DateTimeOffset.Now - timeline.LastUpdatedTime).TotalMilliseconds * media.Rate;
                media.Duration = (long)(length * 1000);
                media.Position = (long)Math.Clamp(position, 0, media.Duration.Value);
            }
            if (playing)
            {
                LastHidden = null;
                return Done(media);
            }
            paused ??= media;
        }
        LastHidden = shortOne == null ? hiddenPlaying : null;
        return Done(shortOne ?? paused);

        Media? Done(Media? result)
        {
            if (!netflixSeen) netflix.Reset();
            return result;
        }
    }

    private static string[] WindowTitles()
    {
        var titles = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!string.IsNullOrEmpty(p.MainWindowTitle)) titles.Add(p.MainWindowTitle);
            }
            catch (InvalidOperationException) { }
            finally { p.Dispose(); }
        }
        return titles.ToArray();
    }

    /// <summary>
    /// Whether the title is a YouTube ad: during an ad YouTube reports the ad as the video, while the
    /// browser window still carries the real video's title ("&lt;video&gt; - YouTube - Vivaldi"). So
    /// with a YouTube page open in a window, a title that no window shows is taken for an ad.
    /// </summary>
    public static bool IsYouTubeAd(string title, IEnumerable<string> windows)
    {
        var youtube = windows.Where(w => w.Contains(" - YouTube ") || w.EndsWith(" - YouTube")).ToList();
        if (youtube.Count == 0) return false;
        return !youtube.Any(w => w.Contains(title, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The session's thumbnail, at most 320 px wide; null without one.</summary>
    public static async Task<Thumbnail?> ThumbnailAsync(GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        if (props?.Thumbnail == null) return null;
        using var winrt = await Wait(props.Thumbnail.OpenReadAsync()).ConfigureAwait(false);
        using var source = winrt.AsStreamForRead();
        using var copy = new MemoryStream();
        await source.CopyToAsync(copy).ConfigureAwait(false);
        if (copy.Length < 100) return null;
        copy.Position = 0;
        var decoder = BitmapDecoder.Create(copy, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        double scale = Math.Min(1, 320.0 / frame.PixelWidth);
        BitmapSource picture = scale < 1 ? new TransformedBitmap(frame, new ScaleTransform(scale, scale)) : frame;
        // JPEG has no transparency: some apps send PNGs with it.
        picture = new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 80 };
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using var jpeg = new MemoryStream();
        encoder.Save(jpeg);
        var shown = new BitmapImage();
        shown.BeginInit();
        shown.CacheOption = BitmapCacheOption.OnLoad;
        shown.StreamSource = new MemoryStream(jpeg.ToArray());
        shown.EndInit();
        shown.Freeze();
        return new Thumbnail(Convert.ToBase64String(jpeg.ToArray()), shown);
    }
}
