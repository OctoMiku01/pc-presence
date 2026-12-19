# pc-presence

Shows on [mikubeam.de](https://mikubeam.de) what I'm watching on my PC: the "Watching" row in the
"Right now" box (and "Last watched" once nothing plays).

It reads Windows' media controls – the same source as the volume overlay and the lock screen – so it
sees videos in any browser and in apps, with title, channel, thumbnail and the position in the
video. Every minute while a video plays, and right away when it is paused, plays again or jumps,
it sends them to the website (`POST /api/watching`), so the row disappears by itself when the PC is
off. The website shows "Watching · 12:34 / 45:00", Discord a progress bar (through discord-presence).

Runs on Windows PowerShell 5.1 (`powershell.exe`, part of Windows). Nothing to install.

## Setup

1. Copy `config.example.json` to `config.json` and put the website's `PRESENCE_TOKEN` into
   `site.token` (the same token as in discord-presence).
2. Check what it sees: `powershell -ExecutionPolicy Bypass -File pc-presence.ps1 -Show`
3. Double-click `start-hidden.vbs`. It runs without a window and adds itself to the autostart;
   `autostart.ps1 -Remove` takes it out again.

`stop.cmd` stops it and clears the row on the website at once. The log is `pc-presence.log`.

## What counts

| Setting | Default | |
|---|---|---|
| `minSeconds` | 20 | A video shows up after playing this long (no previews or quick clicks). |
| `minDuration` | 90 | Anything shorter is left out: YouTube Shorts, and ads. |
| `pauseSeconds` | 60 | Paused longer than this counts as stopped. |
| `excludeApps` | `["Spotify"]` | Apps to ignore (part of the app id Windows reports, see `-Show`). |
| `block` | `[]` | Regular expressions; a title or channel matching one is never sent. |

- **YouTube ads:** during an ad YouTube reports the ad as the video. While a YouTube page is open,
  a title that no browser window shows counts as an ad, and the video before it just goes on.
- **Music videos:** music is already covered by the scrobbler apps (Web Scrobbler, Pano Scrobbler).
  The website checks every video against the song playing right now and hides it if it is that
  song, so a music video doesn't show up twice.
- **Private tabs:** Windows doesn't say whether a browser tab is private, so videos in private /
  incognito windows are sent too. Use `block`, or the pause on the website's `/admin`.
- Only one copy runs at a time.
