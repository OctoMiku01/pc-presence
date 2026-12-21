using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;

namespace PcPresence;

public sealed record DiscordTrackInfo(
    string Name,
    string Artist,
    string? Album,
    string? Url,
    string? Cover,
    long DurationMs,
    long? StartedAtMs,
    long EffectiveStartMs,
    BitmapImage? CoverImage = null);

public sealed record DiscordVideoInfo(
    string Title,
    string? Channel,
    long? StartMs,
    string? Thumb,
    long? PositionMs,
    long? DurationMs,
    bool Paused,
    string? Device,
    BitmapImage? ThumbImage = null);

public sealed record DiscordGameInfo(
    string Name,
    string? Details,
    string? State,
    long StartMs,
    string? Icon,
    BitmapImage? IconImage = null);

public sealed record DiscordRawActivity(
    int Type,
    string Name,
    string? ApplicationId,
    string? Details,
    string? State,
    long? TimestampStartMs,
    long? CreatedAtMs,
    string? LargeImage);

public sealed record DiscordPresenceSnapshot(
    string Status,
    IReadOnlyList<DiscordRawActivity> Activities);

public sealed record DiscordLeaderResult(
    string? Leader,
    bool IsLeader,
    bool Supported);

public sealed record DiscordTestResult(
    string BotUsername,
    string MusicAppName,
    string? WatchingAppName);
