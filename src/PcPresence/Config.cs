using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PcPresence;

/// <summary>
/// The settings in config.json next to the exe – the same file and fields as the PowerShell
/// version, plus a few new ones (sharing, hide, seenApps). Written back when changed in the window.
/// </summary>
public sealed class Config
{
    public SiteConfig Site { get; set; } = new();
    public string Device { get; set; } = "pc";
    /// <summary>A video counts once it has played this long (skips previews and quick clicks).</summary>
    public int MinSeconds { get; set; } = 20;
    /// <summary>Anything shorter is left out: YouTube reports its ads as the video, and Shorts.</summary>
    public int MinDuration { get; set; } = 90;
    /// <summary>Paused longer than this means stopped; 0 = a paused video stays until it is closed.</summary>
    public int PauseSeconds { get; set; } = 600;
    /// <summary>Gone from Windows' media controls (tab closed, PC locked) this long means stopped.</summary>
    public const int GoneSeconds = 60;
    /// <summary>Apps to ignore: part of the app id Windows reports (e.g. "Spotify").</summary>
    public List<string> ExcludeApps { get; set; } = new() { "Spotify" };
    /// <summary>Regular expressions; a title or channel matching one is never sent (advanced, file only).</summary>
    public List<string> Block { get; set; } = new();
    /// <summary>Words; a title or channel containing one is never sent (case doesn't matter).</summary>
    public List<string> Hide { get; set; } = new();
    /// <summary>
    /// Recognise YouTube ads by the browser's window title (see MediaReader.IsYouTubeAd). Not needed
    /// with YouTube Premium or an ad blocker, and it can be wrong now and then: off then.
    /// </summary>
    public bool DetectAds { get; set; } = true;
    /// <summary>The Start menu shortcut was made (on the first start); not made again if deleted.</summary>
    public bool StartMenuShortcut { get; set; }
    /// <summary>App ids seen playing something, for the list in the window.</summary>
    public List<string> SeenApps { get; set; } = new();
    /// <summary>Off = nothing is sent.</summary>
    public bool Sharing { get; set; } = true;
    /// <summary>Optional deadline for a temporary snooze; automatically cleared once passed.</summary>
    public DateTimeOffset? SharingUntil { get; set; }
    /// <summary>The newest version on GitHub as last seen, and when that was checked.</summary>
    public string? LatestVersion { get; set; }
    public DateTimeOffset? LatestCheckedAt { get; set; }
    /// <summary>Optional local Discord RPC &amp; Bot Gateway fallback when discord-presence is unavailable.</summary>
    public DiscordFallbackConfig Discord { get; set; } = new();

    public sealed class SiteConfig
    {
        public string Url { get; set; } = "https://mikubeam.de";
        public string Token { get; set; } = "";
    }

    public sealed class DiscordEnabledConfig
    {
        public bool Music { get; set; } = true;
        public bool Watching { get; set; } = true;
        public bool Games { get; set; } = true;
    }

    public sealed class DiscordFallbackConfig
    {
        /// <summary>"auto" (take over when discord-presence is offline and Discord desktop is open), "force", or "off".</summary>
        public string Mode { get; set; } = "auto";
        public string ClientId { get; set; } = "";
        public string WatchingClientId { get; set; } = "";
        public string BotToken { get; set; } = "";
        public string UserId { get; set; } = "";
        public bool SpotifyStepAside { get; set; } = true;
        public DiscordEnabledConfig Enabled { get; set; } = new();

        [JsonIgnore] public string NormalizedMode => (Mode ?? "auto").Trim().ToLowerInvariant() switch
        {
            "force" => "force",
            "off" => "off",
            _ => "auto",
        };
        [JsonIgnore] public string CleanClientId => (ClientId ?? "").Trim();
        [JsonIgnore] public string CleanWatchingClientId => (WatchingClientId ?? "").Trim();
        [JsonIgnore] public string CleanBotToken => (BotToken ?? "").Trim();
        [JsonIgnore] public string CleanUserId => (UserId ?? "").Trim();
        [JsonIgnore] public bool MusicConfigured => CleanClientId.Length > 0;
        [JsonIgnore] public bool WatchingConfigured => CleanWatchingClientId.Length > 0;
        [JsonIgnore] public bool GamesConfigured => CleanBotToken.Length > 0 && CleanUserId.Length > 0;
    }

    [JsonIgnore] public string SiteUrl => (string.IsNullOrWhiteSpace(Site.Url) ? "https://mikubeam.de" : Site.Url.Trim()).TrimEnd('/');
    [JsonIgnore] public string Token => Site.Token?.Trim() ?? "";
    [JsonIgnore] public bool IsSnoozed => Sharing && SharingUntil is DateTimeOffset u && u > DateTimeOffset.Now;
    [JsonIgnore] public bool IsEffectivelySharing => Sharing && (SharingUntil == null || SharingUntil <= DateTimeOffset.Now);

    public static string Folder => AppContext.BaseDirectory;
    public static string FilePath => Path.Combine(Folder, "config.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object gate = new();

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Json) ?? new Config();
        }
        catch (Exception e)
        {
            Log.Write($"config.json unreadable, using defaults: {e.Message}");
        }
        return new Config();
    }

    public void Save()
    {
        lock (gate)
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
    }

    public bool IsExcluded(string app) =>
        ExcludeApps.Any(a => !string.IsNullOrWhiteSpace(a) && app.Contains(a.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>On the hide list or matching a block pattern: never sent.</summary>
    public bool IsHidden(string title, string channel) => MatchHiddenRule(title, channel) != null;

    /// <summary>Returns the matched hide word or block regex pattern, or null if not hidden.</summary>
    public string? MatchHiddenRule(string title, string channel)
    {
        string text = title + "\n" + channel;
        foreach (string w in Hide)
        {
            string trimmed = w.Trim();
            if (trimmed.Length > 0 && text.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                return trimmed;
        }
        foreach (string pattern in Block)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            try
            {
                if (Regex.IsMatch(title, pattern, RegexOptions.IgnoreCase) || Regex.IsMatch(channel, pattern, RegexOptions.IgnoreCase))
                    return pattern.Trim();
            }
            catch (ArgumentException) { /* a broken pattern blocks nothing */ }
        }
        return null;
    }

    /// <summary>Remembers an app seen playing; true if it is new.</summary>
    public bool AddSeen(string app)
    {
        lock (gate)
        {
            if (SeenApps.Contains(app, StringComparer.OrdinalIgnoreCase)) return false;
            SeenApps.Add(app);
            return true;
        }
    }
}
