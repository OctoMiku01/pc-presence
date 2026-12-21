using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PcPresence;

/// <summary>
/// Takes over discord-presence's three jobs (Music RPC, Watching RPC, Games sync via Bot Gateway)
/// when discord-presence is offline and local Discord desktop IPC is reachable.
/// Independent of Watching-sharing pause/snooze.
/// </summary>
public sealed partial class DiscordFallbackEngine : IAsyncDisposable
{
    private const int LeaderCheckSeconds = 30;
    private const int MusicPollSeconds = 10;
    private const int WatchingPollSeconds = 15;
    private const int SiteHeartbeatSeconds = 60;
    private static readonly TimeSpan SessionGrace = TimeSpan.FromMinutes(3);

    private sealed class GameSession
    {
        public long StartMs { get; set; }
        public DateTimeOffset? GoneSince { get; set; }
    }

    private readonly Config config;
    private readonly SemaphoreSlim pokeSignal = new(0, 1);
    private readonly SemaphoreSlim musicGate = new(1, 1);
    private readonly SemaphoreSlim watchingGate = new(1, 1);
    private readonly SemaphoreSlim connGate = new(1, 1);
    private readonly Dictionary<string, GameSession> sessions = new(StringComparer.Ordinal);
    private readonly object sessionGate = new();

    private DiscordIpc? musicIpc;
    private DiscordIpc? watchIpc;
    private DiscordGateway? gateway;
    private string? activeMusicClientId;
    private string? activeWatchClientId;
    private string? activeBotToken;
    private string? activeUserId;

    private string? currentTrackKey;
    private string sentMusicJson = "null";
    private string? currentVideoKey;
    private string sentWatchJson = "null";
    private long? lastWatchStartMs;
    private long? lastWatchEndMs;

    private int presenceSeq;
    private CancellationTokenSource? pushDebounceCts;
    private string? pushedPresenceJson;
    private int pushFailCount;
    private DateTimeOffset? nextPushRetryAt;

    private DateTimeOffset nextLeaderCheck = DateTimeOffset.MinValue;
    private DateTimeOffset nextMusicPoll = DateTimeOffset.MinValue;
    private DateTimeOffset nextWatchPoll = DateTimeOffset.MinValue;
    private DateTimeOffset nextSiteHeartbeat = DateTimeOffset.MinValue;
    private bool leaseClaimed;
    private bool isActive;
    private bool stopped;

    public bool IsActive => isActive;
    public bool DiscordPipeAvailable { get; private set; }
    public string? CurrentLeader { get; private set; }
    public string StatusSummary { get; private set; } = "Off";
    public string? LastError { get; private set; }

    public DiscordTrackInfo? CurrentTrack { get; private set; }
    public DiscordVideoInfo? CurrentVideo { get; private set; }
    public string DiscordStatus { get; private set; } = "offline";
    public IReadOnlyList<DiscordGameInfo> CurrentGames { get; private set; } = Array.Empty<DiscordGameInfo>();
    public bool SpotifyActive { get; private set; }

    public bool MusicIpcConnected => musicIpc?.Connected == true;
    public bool WatchIpcConnected => watchIpc?.Connected == true;
    public bool GatewayReady => gateway?.Ready == true;
    public string? GatewayBotName => gateway?.BotUsername;

    public event Action? Changed;

    public DiscordFallbackEngine(Config config) => this.config = config;

    public void Poke()
    {
        nextLeaderCheck = DateTimeOffset.MinValue;
        nextMusicPoll = DateTimeOffset.MinValue;
        nextWatchPoll = DateTimeOffset.MinValue;
        if (pokeSignal.CurrentCount == 0) pokeSignal.Release();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !stopped)
        {
            var now = DateTimeOffset.Now;
            var d = config.Discord;
            string mode = d.NormalizedMode;
            bool configured = config.Token.Length > 0 && (d.MusicConfigured || d.WatchingConfigured || d.GamesConfigured);

            DiscordPipeAvailable = DiscordIpc.IsPipePresent();

            bool shouldRun = false;
            if (mode == "off" || !configured)
            {
                if (leaseClaimed && config.Token.Length > 0)
                {
                    leaseClaimed = false;
                    try { await DiscordSiteClient.ReportLeaderAsync(config.SiteUrl, config.Token, "pc", false, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception) { }
                }
                CurrentLeader = null;
                LastError = null;
                StatusSummary = mode == "off" ? "Off" : "Not configured";
            }
            else if (mode == "force")
            {
                shouldRun = true;
                StatusSummary = DiscordPipeAvailable ? "Forced on" : "Forced on (Discord not running)";
                if (now >= nextLeaderCheck)
                {
                    nextLeaderCheck = now.AddSeconds(LeaderCheckSeconds);
                    try
                    {
                        var res = await DiscordSiteClient.ReportLeaderAsync(config.SiteUrl, config.Token, "pc", DiscordPipeAvailable, ct).ConfigureAwait(false);
                        leaseClaimed = DiscordPipeAvailable;
                        CurrentLeader = res.Leader;
                        LastError = null;
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { LastError = Website.Reason(ex); }
                }
            }
            else // mode == "auto"
            {
                if (!DiscordPipeAvailable)
                {
                    if (leaseClaimed)
                    {
                        leaseClaimed = false;
                        try { await DiscordSiteClient.ReportLeaderAsync(config.SiteUrl, config.Token, "pc", false, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        catch (Exception) { }
                    }
                    if (now >= nextLeaderCheck)
                    {
                        nextLeaderCheck = now.AddSeconds(LeaderCheckSeconds);
                        try
                        {
                            var res = await DiscordSiteClient.GetLeaderAsync(config.SiteUrl, config.Token, "pc", ct).ConfigureAwait(false);
                            CurrentLeader = res.Leader;
                            LastError = null;
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception ex) { LastError = Website.Reason(ex); }
                    }
                    StatusSummary = CurrentLeader == "primary"
                        ? "Standby (discord-presence active)"
                        : "Waiting (Discord not running)";
                }
                else
                {
                    if (now >= nextLeaderCheck)
                    {
                        nextLeaderCheck = now.AddSeconds(LeaderCheckSeconds);
                        try
                        {
                            var res = await DiscordSiteClient.ReportLeaderAsync(config.SiteUrl, config.Token, "pc", true, ct).ConfigureAwait(false);
                            leaseClaimed = true;
                            CurrentLeader = res.Leader;
                            shouldRun = res.Supported && res.IsLeader;
                            LastError = res.Supported ? null : "Website missing /api/discord-leader";
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception ex)
                        {
                            LastError = Website.Reason(ex);
                            shouldRun = false;
                        }
                    }
                    else
                    {
                        shouldRun = isActive;
                    }

                    StatusSummary = shouldRun
                        ? "Fallback active"
                        : CurrentLeader == "primary"
                            ? "Standby (discord-presence active)"
                            : LastError != null ? $"Error: {LastError}" : "Standby";
                }
            }

            if (shouldRun != isActive)
            {
                isActive = shouldRun;
                Log.Write(isActive
                    ? $"Discord fallback active (mode: {mode})"
                    : $"Discord fallback stopped ({StatusSummary})");
                NotifyChanged();
            }

            await ReconcileConnectionsAsync(isActive).ConfigureAwait(false);

            if (isActive)
            {
                if (d.Enabled.Music && d.MusicConfigured)
                {
                    if (now >= nextMusicPoll)
                    {
                        nextMusicPoll = now.AddSeconds(MusicPollSeconds);
                        await UpdateMusicAsync(ct).ConfigureAwait(false);
                    }
                }
                else if (sentMusicJson != "null" || CurrentTrack != null)
                {
                    await ClearMusicAsync().ConfigureAwait(false);
                }

                if (d.Enabled.Watching && d.WatchingConfigured)
                {
                    if (now >= nextWatchPoll)
                    {
                        nextWatchPoll = now.AddSeconds(WatchingPollSeconds);
                        await UpdateWatchingAsync(ct).ConfigureAwait(false);
                    }
                }
                else if (sentWatchJson != "null" || CurrentVideo != null)
                {
                    await ClearWatchingAsync().ConfigureAwait(false);
                }

                if (d.Enabled.Games && d.GamesConfigured)
                {
                    if (gateway?.Ready == true && now >= nextSiteHeartbeat && (nextPushRetryAt == null || now >= nextPushRetryAt.Value))
                    {
                        nextSiteHeartbeat = now.AddSeconds(SiteHeartbeatSeconds);
                        await PushGamesAsync(DiscordStatus, CurrentGames, ct).ConfigureAwait(false);
                    }
                }
                else if (pushedPresenceJson != null)
                {
                    pushedPresenceJson = null;
                    await PushGamesAsync("offline", Array.Empty<DiscordGameInfo>(), ct, isClear: true).ConfigureAwait(false);
                }
            }

            NotifyChanged();
            try
            {
                await pokeSignal.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task StopAsync()
    {
        stopped = true;
        pushDebounceCts?.Cancel();
        bool wasActive = isActive;
        isActive = false;

        var tasks = new List<Task>();
        if (musicIpc != null) tasks.Add(musicIpc.StopAsync());
        if (watchIpc != null) tasks.Add(watchIpc.StopAsync());
        if (gateway != null) tasks.Add(gateway.StopAsync());
        if (leaseClaimed && config.Token.Length > 0)
        {
            leaseClaimed = false;
            tasks.Add(DiscordSiteClient.ReportLeaderAsync(config.SiteUrl, config.Token, "pc", false));
        }
        if (wasActive && config.Discord.GamesConfigured && config.Token.Length > 0)
            tasks.Add(DiscordSiteClient.PushPresenceAsync(config.SiteUrl, config.Token, "offline", Array.Empty<DiscordGameInfo>()));

        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task ReconcileConnectionsAsync(bool active)
    {
        await connGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var d = config.Discord;

            bool wantMusic = active && d.Enabled.Music && d.MusicConfigured;
            string desiredMusicId = wantMusic ? d.CleanClientId : "";
            if (desiredMusicId != (activeMusicClientId ?? ""))
            {
                if (musicIpc != null)
                {
                    await musicIpc.DisposeAsync().ConfigureAwait(false);
                    musicIpc = null;
                }
                activeMusicClientId = desiredMusicId;
                sentMusicJson = "null";
                if (wantMusic)
                {
                    musicIpc = new DiscordIpc("Music", desiredMusicId);
                    musicIpc.StateChanged += NotifyChanged;
                    musicIpc.Start();
                    nextMusicPoll = DateTimeOffset.MinValue;
                }
                else
                {
                    CurrentTrack = null;
                    currentTrackKey = null;
                }
            }

            bool wantWatch = active && d.Enabled.Watching && d.WatchingConfigured;
            string desiredWatchId = wantWatch ? d.CleanWatchingClientId : "";
            if (desiredWatchId != (activeWatchClientId ?? ""))
            {
                if (watchIpc != null)
                {
                    await watchIpc.DisposeAsync().ConfigureAwait(false);
                    watchIpc = null;
                }
                activeWatchClientId = desiredWatchId;
                sentWatchJson = "null";
                lastWatchStartMs = null;
                lastWatchEndMs = null;
                if (wantWatch)
                {
                    watchIpc = new DiscordIpc("Watching", desiredWatchId);
                    watchIpc.StateChanged += NotifyChanged;
                    watchIpc.Start();
                    nextWatchPoll = DateTimeOffset.MinValue;
                }
                else
                {
                    CurrentVideo = null;
                    currentVideoKey = null;
                }
            }

            bool wantBot = active && d.CleanBotToken.Length > 0 && d.CleanUserId.Length > 0
                && (d.Enabled.Games || (d.Enabled.Music && d.SpotifyStepAside));
            string desiredBot = wantBot ? d.CleanBotToken : "";
            string desiredUser = wantBot ? d.CleanUserId : "";
            if (desiredBot != (activeBotToken ?? "") || desiredUser != (activeUserId ?? ""))
            {
                if (gateway != null)
                {
                    await gateway.DisposeAsync().ConfigureAwait(false);
                    gateway = null;
                }
                activeBotToken = desiredBot;
                activeUserId = desiredUser;
                SpotifyActive = false;
                if (wantBot)
                {
                    gateway = new DiscordGateway(desiredBot, desiredUser, OnPresenceAsync);
                    gateway.StateChanged += NotifyChanged;
                    gateway.Start();
                    nextSiteHeartbeat = DateTimeOffset.Now.AddSeconds(SiteHeartbeatSeconds);
                }
                else
                {
                    DiscordStatus = "offline";
                    CurrentGames = Array.Empty<DiscordGameInfo>();
                    pushedPresenceJson = null;
                }
            }
        }
        finally
        {
            connGate.Release();
        }
    }

    private async Task UpdateMusicAsync(CancellationToken ct)
    {
        if (!await musicGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var track = await DiscordSiteClient.FetchNowPlayingAsync(config.SiteUrl, config.Token, ct).ConfigureAwait(false);
            string? key = track == null ? null : $"{track.Artist}|{track.Name}|{track.StartedAtMs}";
            if (key != currentTrackKey)
            {
                currentTrackKey = key;
                CurrentTrack = track;
                Log.Write(track != null ? $"Discord music: {track.Artist} – {track.Name}" : "Discord music stopped");
            }
            else if (track != null) CurrentTrack = track;

            bool suppress = config.Discord.SpotifyStepAside && SpotifyActive;
            var activity = CurrentTrack != null && !suppress ? BuildMusicActivity(CurrentTrack) : null;
            string json = activity?.ToJsonString() ?? "null";
            if (json != sentMusicJson && musicIpc != null)
            {
                sentMusicJson = json;
                await musicIpc.SetActivityAsync(activity).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LastError = Website.Reason(ex); }
        finally { musicGate.Release(); }
    }

    private async Task ClearMusicAsync()
    {
        CurrentTrack = null;
        currentTrackKey = null;
        sentMusicJson = "null";
        if (musicIpc != null) await musicIpc.SetActivityAsync(null).ConfigureAwait(false);
    }

    private static JsonObject BuildMusicActivity(DiscordTrackInfo track)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long? end = track.DurationMs > 0 ? track.EffectiveStartMs + track.DurationMs : null;
        string artistUrl = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(track.Artist)}";
        string buttonLabel = track.Url?.StartsWith("https://music.youtube.com/", StringComparison.OrdinalIgnoreCase) == true
            ? "Listen on YouTube Music" : "Listen on YouTube";
        string? cover = LimitUrl(track.Cover, 256);
        string? buttonUrl = LimitUrl(track.Url, 512);

        var timestamps = new JsonObject { ["start"] = track.EffectiveStartMs };
        if (end is long e && now < e) timestamps["end"] = e;

        var obj = new JsonObject
        {
            ["type"] = 2,
            ["status_display_type"] = 2,
            ["details"] = Field(track.Name),
            ["state"] = Field(track.Artist),
            ["timestamps"] = timestamps,
            ["instance"] = false,
        };
        string? detailsUrl = LimitUrl(track.Url, 256);
        if (detailsUrl != null) obj["details_url"] = detailsUrl;
        string? stateUrl = LimitUrl(artistUrl, 256);
        if (stateUrl != null) obj["state_url"] = stateUrl;
        if (cover != null)
        {
            var assets = new JsonObject { ["large_image"] = cover };
            if (!SameText(track.Album, track.Name))
            {
                string? albumField = Field(track.Album);
                if (albumField != null) assets["large_text"] = albumField;
            }
            obj["assets"] = assets;
        }
        if (buttonUrl != null)
            obj["buttons"] = new JsonArray { new JsonObject { ["label"] = buttonLabel, ["url"] = buttonUrl } };
        return obj;
    }

    private async Task UpdateWatchingAsync(CancellationToken ct)
    {
        if (!await watchingGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var video = await DiscordSiteClient.FetchNowWatchingAsync(config.SiteUrl, config.Token, ct).ConfigureAwait(false);
            string? key = video == null ? null : $"{video.Title}|{video.Channel}";
            if (key != currentVideoKey)
            {
                currentVideoKey = key;
                Log.Write(video != null ? $"Discord watching: {video.Title}" : "Discord video stopped");
            }
            CurrentVideo = video;

            var activity = video != null ? BuildWatchingActivity(video) : null;
            string json = activity?.ToJsonString() ?? "null";
            if (json != sentWatchJson && watchIpc != null)
            {
                sentWatchJson = json;
                await watchIpc.SetActivityAsync(activity).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LastError = Website.Reason(ex); }
        finally { watchingGate.Release(); }
    }

    private async Task ClearWatchingAsync()
    {
        CurrentVideo = null;
        currentVideoKey = null;
        sentWatchJson = "null";
        lastWatchStartMs = null;
        lastWatchEndMs = null;
        if (watchIpc != null) await watchIpc.SetActivityAsync(null).ConfigureAwait(false);
    }

    private JsonObject BuildWatchingActivity(DiscordVideoInfo video)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long since = video.StartMs is long s && s <= now + 60_000 ? Math.Min(s, now) : now;
        JsonObject? timestamps = null;
        if (!video.Paused)
        {
            if (video.PositionMs is long pos && video.DurationMs is long dur && dur > 0)
            {
                long start = now - pos;
                if (lastWatchStartMs is long ps && lastWatchEndMs is long pe && Math.Abs(ps - start) < 3_000 && (pe - ps) == dur)
                    timestamps = new JsonObject { ["start"] = ps, ["end"] = pe };
                else
                {
                    lastWatchStartMs = start;
                    lastWatchEndMs = start + dur;
                    timestamps = new JsonObject { ["start"] = start, ["end"] = start + dur };
                }
            }
            else
            {
                lastWatchStartMs = null;
                lastWatchEndMs = null;
                timestamps = new JsonObject { ["start"] = since };
            }
        }
        else
        {
            lastWatchStartMs = null;
            lastWatchEndMs = null;
        }

        var assets = new JsonObject();
        string? thumb = LimitUrl(video.Thumb, 256);
        if (thumb != null) assets["large_image"] = thumb;
        if (video.Device is "pc" or "phone")
        {
            assets["small_image"] = video.Device;
            assets["small_text"] = video.Device == "phone" ? "Phone" : "PC";
        }

        string? stateText = video.Paused
            ? $"Paused{(video.Channel != null ? $" · {video.Channel}" : "")}"
            : video.Channel;

        var obj = new JsonObject
        {
            ["type"] = 3,
            ["status_display_type"] = 2,
            ["details"] = Field(video.Title),
            ["state"] = Field(stateText),
            ["instance"] = false,
        };
        if (timestamps != null) obj["timestamps"] = timestamps;
        if (assets.Count > 0) obj["assets"] = assets;
        return obj;
    }

    private async Task OnPresenceAsync(DiscordPresenceSnapshot snapshot)
    {
        bool wasSpotify = SpotifyActive;
        SpotifyActive = snapshot.Activities.Any(a => a.Type == 2 && string.Equals(a.Name, "Spotify", StringComparison.Ordinal));
        if (wasSpotify != SpotifyActive && config.Discord.SpotifyStepAside && config.Discord.Enabled.Music)
            Poke();

        pushDebounceCts?.Cancel();
        int seq = Interlocked.Increment(ref presenceSeq);

        var rawGames = snapshot.Activities
            .Where(a => a.Type == 0 && !string.IsNullOrWhiteSpace(a.Name) && a.ApplicationId != config.Discord.CleanClientId)
            .ToList();

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var gameList = new List<DiscordGameInfo>(rawGames.Count);
        ForgetEndedSessions(new HashSet<string>(rawGames.Select(a => a.Name), StringComparer.Ordinal));

        foreach (var a in rawGames)
        {
            long start = SessionStart(a.Name, a.TimestampStartMs ?? a.CreatedAtMs, nowMs);
            string? icon = !string.IsNullOrWhiteSpace(a.ApplicationId)
                ? await DiscordSiteClient.FetchDiscordAppIconAsync(a.ApplicationId).ConfigureAwait(false)
                : null;
            icon ??= AssetUrl(a);
            gameList.Add(new DiscordGameInfo(a.Name, a.Details, a.State, start, icon));
        }

        if (seq != Volatile.Read(ref presenceSeq)) return;
        DiscordStatus = snapshot.Status;
        CurrentGames = gameList;
        NotifyChanged();

        if (!isActive || !config.Discord.Enabled.Games || !config.Discord.GamesConfigured) return;

        var cts = new CancellationTokenSource();
        pushDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2_000, cts.Token).ConfigureAwait(false);
                string nextJson = SerializePresence(DiscordStatus, CurrentGames);
                if (nextJson != pushedPresenceJson)
                    await PushGamesAsync(DiscordStatus, CurrentGames, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task PushGamesAsync(string status, IReadOnlyList<DiscordGameInfo> games, CancellationToken ct, bool isClear = false)
    {
        if (!config.Discord.GamesConfigured || config.Token.Length == 0) return;
        try
        {
            await DiscordSiteClient.PushPresenceAsync(config.SiteUrl, config.Token, status, games, ct).ConfigureAwait(false);
            pushFailCount = 0;
            nextPushRetryAt = null;
            string json = SerializePresence(status, games);
            if (!isClear && json != pushedPresenceJson)
            {
                pushedPresenceJson = json;
                string summary = games.Count > 0 ? string.Join(", ", games.Select(g => g.Name)) : "no game";
                Log.Write($"Discord fallback website: {summary} ({status})");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LastError = Website.Reason(ex);
            pushFailCount++;
            double secs = Math.Min(5 * Math.Pow(2, Math.Min(pushFailCount - 1, 6)), 300);
            nextPushRetryAt = DateTimeOffset.Now.AddSeconds(secs);
        }
    }

    private static string SerializePresence(string status, IReadOnlyList<DiscordGameInfo> games)
        => status + "|" + string.Join(";", games.Select(g => $"{g.Name}:{g.Details}:{g.State}:{g.StartMs}:{g.Icon}"));

    private long SessionStart(string name, long? reported, long nowMs)
    {
        lock (sessionGate)
        {
            long start = reported ?? nowMs;
            if (!sessions.TryGetValue(name, out var s))
            {
                sessions[name] = new GameSession { StartMs = start };
                return start;
            }
            s.StartMs = Math.Min(s.StartMs, start);
            s.GoneSince = null;
            return s.StartMs;
        }
    }

    private void ForgetEndedSessions(HashSet<string> playing)
    {
        lock (sessionGate)
        {
            var now = DateTimeOffset.Now;
            var toRemove = new List<string>();
            foreach (var kv in sessions)
            {
                if (kv.Value.GoneSince is DateTimeOffset gone && now - gone > SessionGrace)
                    toRemove.Add(kv.Key);
                else if (!playing.Contains(kv.Key))
                    kv.Value.GoneSince ??= now;
            }
            foreach (string key in toRemove) sessions.Remove(key);
        }
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsRegex();

    private static string? AssetUrl(DiscordRawActivity a)
    {
        string? image = a.LargeImage;
        if (string.IsNullOrEmpty(image)) return null;
        if (image.StartsWith("mp:", StringComparison.Ordinal))
            return $"https://media.discordapp.net/{image[3..]}";
        if (DigitsRegex().IsMatch(image) && !string.IsNullOrEmpty(a.ApplicationId))
            return $"https://cdn.discordapp.com/app-assets/{a.ApplicationId}/{image}.png?size=128";
        return null;
    }

    private static string? Field(string? s)
    {
        string t = (s ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.Length < 2) return t + " ";
        return t.Length > 128 ? t[..127] + "…" : t;
    }

    private static string? LimitUrl(string? url, int max)
        => !string.IsNullOrEmpty(url) && url.Length <= max ? url : null;

    private static bool SameText(string? a, string? b)
        => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private void NotifyChanged() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        pushDebounceCts?.Dispose();
        if (musicIpc != null) await musicIpc.DisposeAsync().ConfigureAwait(false);
        if (watchIpc != null) await watchIpc.DisposeAsync().ConfigureAwait(false);
        if (gateway != null) await gateway.DisposeAsync().ConfigureAwait(false);
        pokeSignal.Dispose();
        musicGate.Dispose();
        watchingGate.Dispose();
        connGate.Dispose();
    }
}
