# pc-presence

Shows on [mikubeam.de](https://mikubeam.de) what I'm watching on my PC: the "Watching" row in the
"Right now" box (and "Last watched" once nothing plays).

It reads Windows' media controls – the same source as the volume overlay and the lock screen – so it
sees videos in any browser and in apps, with title, channel, thumbnail and the position in the
video. Every minute (also while paused), and right away when it is paused, plays again or jumps,
it sends them to the website (`POST /api/watching`), so the row disappears by itself when the PC is
off. The website shows "Watching · 12:34 / 45:00", Discord a progress bar (through discord-presence).

A small tray app (Windows 10/11) with a window in the Windows 11 look, light or dark like Windows.

## Setup

1. Download `pc-presence.exe` from the [latest release](https://github.com/OctoMiku01/pc-presence/releases/latest)
   and put it in a folder of its own (it keeps `config.json` and `pc-presence.log` next to it).
   It needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0);
   Windows offers to install it on the first start.
2. Start it, enter the website's `PRESENCE_TOKEN` (the same token as in discord-presence) and press
   **Test**.
3. Switch on **Start with Windows**: it then starts in the tray when you sign in.

On the first start it adds itself to the Start menu, so Windows search finds it (deleted, it stays
deleted; if the exe moves, the shortcut moves along).

Closing the window keeps it running in the tray. Left click on the tray icon opens the window, right
click shows what plays, **Sharing** and **Quit** (stops and clears the row on the website at once).
The icon turns grey while Sharing is off.

## The window

- **Now:** the video as the website gets it, with thumbnail and position, and when it was last sent
  (or why sending failed).
- **Sharing:** off = nothing is sent, and the row disappears right away.
- **Show paused videos:** how long a paused video stays on the website as "Paused" (1 minute to
  1 hour, or always). A closed tab or a locked PC ends it after a minute either way.
- **Website:** address and token, **Test** checks both without changing anything.
- **Apps:** every app Windows has seen playing something, each with a switch. Music players stay
  off – songs come from the scrobbler apps.
- **Detect YouTube ads:** see below; switch it off with YouTube Premium or an ad blocker.
- **Hide:** words or channels, one per line; a video whose title or channel contains one is never
  sent and disappears from the website at once.
- **About:** the version and a check for a newer release on GitHub (also done by itself every few
  hours while the window is open), the log and the folder.

## What counts

`config.json` also holds settings without a place in the window:

| Setting | Default | |
|---|---|---|
| `minSeconds` | 20 | A video shows up after playing this long (no previews or quick clicks). |
| `minDuration` | 90 | Anything shorter is left out: YouTube Shorts, and ads. |
| `pauseSeconds` | 600 | Paused longer than this counts as stopped; 0 = never (**Show paused videos**). |
| `excludeApps` | `["Spotify"]` | Apps to ignore (part of the app id; the **Apps** switches write here). |
| `hide` | `[]` | Words; the **Hide** list. |
| `detectAds` | `true` | The **Detect YouTube ads** switch. |
| `block` | `[]` | Regular expressions; a title or channel matching one is never sent. |

- **YouTube ads:** during an ad YouTube reports the ad as the video. While a YouTube page is open,
  a title that no browser window shows counts as an ad, and the video before it just goes on. This
  can mistake a video for an ad when another YouTube tab is in front, so with YouTube Premium (or no
  ads anyway) switch **Detect YouTube ads** off. Short ads are left out by `minDuration` either way.
- **Netflix:** Netflix tells Windows only "Netflix", in its app and in browsers. pc-presence reads
  the series and episode (or the film) from the player's controls instead, the way a screen reader
  does, and keeps the last one read while the controls are hidden. After Netflix moves on to the
  next episode by itself, the new title shows once the controls appear again (move the mouse).
- **Music videos:** music is already covered by the scrobbler apps (Web Scrobbler, Pano Scrobbler).
  The website checks every video against the song playing right now and hides it if it is that
  song, so a music video doesn't show up twice.
- **Private tabs:** Windows doesn't say whether a browser tab is private, so videos in private /
  incognito windows are sent too. Use **Hide**, switch Sharing off, or the pause on the website's
  `/admin`.
- **Locked PC:** while the PC is locked Windows reports no media, so the row disappears after
  a minute.
- Only one copy runs at a time; starting it again opens the window.

## Building

```powershell
dotnet publish src/PcPresence -c Release -o out
```

Needs the .NET 10 SDK and the Windows SDK (10.0.26100) for the media controls' metadata. The project
makes its own projection of just the Windows APIs it uses (C#/WinRT), so the exe stays at about
1.4 MB instead of 25 MB. A pushed tag `v*` builds it on GitHub Actions and publishes the release.

## Before 2.0

Up to 1.x pc-presence was a PowerShell script without a window (in the git history before 2.0). It
started from a shortcut in the Startup folder; switching **Start with Windows** on in the app removes
that shortcut.
