# pc-presence: sends the video being watched on this PC to the website (the "Watching" row).
# Reads Windows' media controls (the same source as the volume overlay and the lock screen): title,
# channel and thumbnail of whatever plays in a browser or app. Needs Windows PowerShell 5.1
# (powershell.exe, part of Windows) – PowerShell 7 can't use these Windows interfaces.
#
#   powershell -ExecutionPolicy Bypass -File pc-presence.ps1          runs until stopped
#   powershell -ExecutionPolicy Bypass -File pc-presence.ps1 -Show    only prints what it sees now
param([switch]$Show)

$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$logFile = Join-Path $dir 'pc-presence.log'

function Write-Log([string]$message) {
  $line = '{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $message
  if ($Show) { Write-Host $line; return }
  # The log is kept short: once it passes 512 KB it starts over.
  if ((Test-Path $logFile) -and (Get-Item $logFile).Length -gt 512KB) { Remove-Item $logFile }
  Add-Content -Path $logFile -Value $line -Encoding UTF8
}

# ---------- Settings (config.json next to this file) ----------

$configFile = Join-Path $dir 'config.json'
if (-not (Test-Path $configFile)) { throw "config.json is missing (copy config.example.json)." }
$config = Get-Content $configFile -Raw -Encoding UTF8 | ConvertFrom-Json
$site = ([string]$config.site.url).TrimEnd('/')
$token = [string]$config.site.token
$device = if ($config.device) { [string]$config.device } else { 'pc' }
# A video counts once it has played this long (skips previews, trailers, quick clicks).
$minSeconds = if ($config.minSeconds) { [int]$config.minSeconds } else { 20 }
# Paused for longer than this means stopped; shorter pauses keep the same "Watching" row.
$pauseSeconds = if ($config.pauseSeconds) { [int]$config.pauseSeconds } else { 60 }
# Anything shorter than this is left out: YouTube reports its ads as the video, and Shorts.
$minDuration = if ($config.minDuration) { [int]$config.minDuration } else { 90 }
$excludeApps = @($config.excludeApps | Where-Object { $_ })
$block = @($config.block | Where-Object { $_ })
if (-not $Show -and (-not $site -or -not $token)) { throw "site.url and site.token must be set in config.json." }

# Only one copy at a time (the autostart and a manual start would otherwise both send).
if (-not $Show) {
  $mutex = New-Object System.Threading.Mutex($false, 'Local\pc-presence')
  if (-not $mutex.WaitOne(0)) { exit }
}

# ---------- Windows media controls ----------

Add-Type -AssemblyName System.Runtime.WindowsRuntime
Add-Type -AssemblyName System.Drawing
$asTaskGeneric = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
  $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
function Wait-Async($operation, [Type]$type) {
  $task = $asTaskGeneric.MakeGenericMethod($type).Invoke($null, @($operation))
  if (-not $task.Wait(5000)) { throw 'Windows media controls did not answer.' }
  $task.Result
}
$null = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType = WindowsRuntime]
$asStreamForRead = [System.IO.WindowsRuntimeStreamExtensions].GetMethod('AsStreamForRead', [Type[]]@([Windows.Storage.Streams.IInputStream]))
$managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]
$propertiesType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties]
$manager = Wait-Async ($managerType::RequestAsync()) $managerType

function Test-Blocked([string]$app, [string]$title, [string]$channel) {
  foreach ($a in $excludeApps) { if ($app -like "*$a*") { return $true } }
  foreach ($pattern in $block) {
    if ($title -match $pattern -or $channel -match $pattern) { return $true }
  }
  $false
}

# Whether the title is a YouTube ad: during an ad YouTube reports the ad as the video, while the
# browser window still carries the real video's title ("<video> - YouTube - Vivaldi"). So with a
# YouTube page open in a window, a title that no window shows is taken for an ad.
# $windows: the titles of all program windows.
function Test-YouTubeAd([string]$title, [string[]]$windows) {
  $youtube = @($windows | Where-Object { $_ -match ' - YouTube( |$)' })
  if (-not $youtube.Count) { return $false }
  foreach ($w in $youtube) { if ($w.IndexOf($title, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $false } }
  $true
}

# The media session that plays right now, preferring the one Windows shows in its overlay:
# @{ app; title; channel; playing; props; position; duration; rate } or $null (position and duration
# in ms, $null when unknown). Something shorter than $minDuration (YouTube
# reports its ads as the video, Shorts) comes back as @{ short = $true } when nothing else plays.
function Get-Media {
  $sessions = @($manager.GetSessions())
  $current = $manager.GetCurrentSession()
  $ordered = @($sessions | Where-Object { $current -and $_.SourceAppUserModelId -eq $current.SourceAppUserModelId }) +
             @($sessions | Where-Object { -not $current -or $_.SourceAppUserModelId -ne $current.SourceAppUserModelId })
  $paused = $null
  $short = $null
  $windows = $null
  foreach ($s in $ordered) {
    $props = Wait-Async ($s.TryGetMediaPropertiesAsync()) $propertiesType
    $title = ([string]$props.Title).Trim()
    if (-not $title) { continue }
    $channel = ([string]$props.Artist).Trim()
    $app = [string]$s.SourceAppUserModelId
    if (Test-Blocked $app $title $channel) { continue }
    $playing = [string]$s.GetPlaybackInfo().PlaybackStatus -eq 'Playing'
    $timeline = $s.GetTimelineProperties()
    $length = ($timeline.EndTime - $timeline.StartTime).TotalSeconds
    if ($playing -and $null -eq $windows) {
      $windows = @(Get-Process | Where-Object { $_.MainWindowTitle } | ForEach-Object { $_.MainWindowTitle })
    }
    if (($length -gt 0 -and $length -lt $minDuration) -or ($playing -and (Test-YouTubeAd $title $windows))) {
      if ($playing -and -not $short) { $short = @{ short = $true; playing = $true } }
      continue
    }
    $media = @{ app = $app; title = $title; channel = $channel; props = $props; playing = $playing
                position = $null; duration = $null; rate = 1.0 }
    # Where the video is: Windows keeps the position of the last update (by the browser or app) and
    # when that was; while playing, the time since is added.
    if ($length -gt 0) {
      $rate = $s.GetPlaybackInfo().PlaybackRate
      if ($rate -gt 0) { $media.rate = [double]$rate }
      $position = $timeline.Position.TotalMilliseconds
      if ($playing -and $timeline.LastUpdatedTime.Year -gt 2000) {
        $position += ([DateTimeOffset]::Now - $timeline.LastUpdatedTime).TotalMilliseconds * $media.rate
      }
      $media.duration = [long]($length * 1000)
      $media.position = [long][Math]::Max(0, [Math]::Min($position, $media.duration))
    }
    if ($playing) { return $media }
    if (-not $paused) { $paused = $media }
  }
  if ($short) { return $short }
  $paused
}

# The session's thumbnail, shrunk to at most 320 px wide, as base64 JPEG; $null without one.
function Get-Thumbnail($props) {
  if (-not $props.Thumbnail) { return $null }
  $stream = Wait-Async ($props.Thumbnail.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
  # PowerShell doesn't see the stream's interfaces, so the conversion to a .NET stream is called
  # through reflection (which can cast it).
  $source = $asStreamForRead.Invoke($null, @($stream))
  $copy = New-Object System.IO.MemoryStream
  try { $source.CopyTo($copy) } finally { $source.Dispose() }
  if ($copy.Length -lt 100) { return $null }
  $copy.Position = 0
  $image = [System.Drawing.Image]::FromStream($copy)
  try {
    $scale = [Math]::Min(1, 320 / $image.Width)
    $w = [int][Math]::Max(1, $image.Width * $scale)
    $h = [int][Math]::Max(1, $image.Height * $scale)
    $bitmap = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.DrawImage($image, 0, 0, $w, $h)
    $g.Dispose()
    $codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
    $params = New-Object System.Drawing.Imaging.EncoderParameters(1)
    $params.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]80)
    $out = New-Object System.IO.MemoryStream
    $bitmap.Save($out, $codec, $params)
    $bitmap.Dispose()
    [Convert]::ToBase64String($out.ToArray())
  } finally {
    $image.Dispose()
  }
}

# ---------- Website ----------

function Send-Watching($item) {
  $body = @{ device = $device; item = $item } | ConvertTo-Json -Compress -Depth 4
  $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
  Invoke-RestMethod -Method Post -Uri "$site/api/watching" -Body $bytes -TimeoutSec 15 `
    -ContentType 'application/json; charset=utf-8' -UserAgent 'pc-presence' `
    -Headers @{ Authorization = "Bearer $token" }
}

$unixMs = { [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() }

if ($Show) {
  $m = Get-Media
  if (-not $m) { Write-Host 'Nothing is playing (or everything playing is excluded).'; exit }
  if ($m.short) { Write-Host "Something shorter than $minDuration s is playing (an ad or a Short): left out."; exit }
  $thumb = Get-Thumbnail $m.props
  $where = if ($null -ne $m.position) { '{0} / {1}' -f [TimeSpan]::FromMilliseconds($m.position).ToString('h\:mm\:ss'), [TimeSpan]::FromMilliseconds($m.duration).ToString('h\:mm\:ss') } else { 'unknown' }
  Write-Host ("App:      {0}`nTitle:    {1}`nChannel:  {2}`nPlaying:  {3}`nPosition: {4}`nThumbnail: {5}" -f $m.app, $m.title, $m.channel, $m.playing, $where,
    $(if ($thumb) { '{0} KB' -f [Math]::Round($thumb.Length * 3 / 4 / 1024) } else { 'none' }))
  exit
}

# ---------- Main loop: look every 5 seconds, report changes at once and the rest every minute ----------
# Changes are: another video, paused or playing again, and a jump in the video (seeking).

Write-Log "Started (device $device, $site)"
$video = $null       # @{ key; title; channel; start (ms); firstSeen; lastPlaying; thumbHash; thumbTried; sentPlaying; sentPosition; sentRate }
$reported = $false   # whether the website currently shows $video
$lastSent = [datetime]::MinValue

while ($true) {
  try {
    $m = Get-Media
    # An ad in the middle of a video keeps the video going; with nothing before it, it is ignored.
    if ($m -and $m.short) {
      $m = if ($video) { @{ title = $video.title; channel = $video.channel; playing = $true; props = $null } } else { $null }
    }
    $now = Get-Date
    $key = if ($m) { "$($m.title)`n$($m.channel)" } else { $null }
    if ($m -and (-not $video -or $video.key -ne $key)) {
      if ($m.playing) {
        $video = @{ key = $key; title = $m.title; channel = $m.channel; start = & $unixMs
                    firstSeen = $now; lastPlaying = $now; thumbHash = $null; thumbTried = $false }
        if ($reported) { Send-Watching $null | Out-Null; $reported = $false; Write-Log 'Stopped (other video)' }
      }
    } elseif ($m -and $m.playing) {
      $video.lastPlaying = $now
    }
    # Stopped: nothing plays any more, or it has stayed paused for too long.
    if ($video -and (-not $m -or $video.key -ne $key -or -not $m.playing) -and ($now - $video.lastPlaying).TotalSeconds -gt $pauseSeconds) {
      if ($reported) { Send-Watching $null | Out-Null; Write-Log "Stopped: $($video.title)" }
      $video = $null; $reported = $false
    }
    $same = $video -and $m -and $video.key -eq $key
    $send = $false
    if ($same -and -not $reported) {
      $send = $m.playing -and ($now - $video.firstSeen).TotalSeconds -ge $minSeconds
    } elseif ($same) {
      if ($m.playing -ne $video.sentPlaying) { $send = $true }
      elseif ($m.playing -and ($now - $lastSent).TotalSeconds -ge 60) { $send = $true }
      elseif ($null -ne $m.position -and $null -ne $video.sentPosition) {
        $expected = $video.sentPosition
        if ($m.playing) { $expected += ($now - $lastSent).TotalMilliseconds * $video.sentRate }
        if ([Math]::Abs($m.position - $expected) -gt 4000) { $send = $true }
      }
    }
    if ($send) {
      $item = @{ title = $video.title; channel = $video.channel; start = $video.start; paused = -not $m.playing }
      if ($null -ne $m.position) { $item.position = $m.position; $item.duration = $m.duration }
      # The thumbnail goes along once; afterwards its hash is enough.
      if ($video.thumbHash) { $item.thumbHash = $video.thumbHash }
      elseif (-not $video.thumbTried -and $m.props) {
        $video.thumbTried = $true
        try { $thumb = Get-Thumbnail $m.props; if ($thumb) { $item.thumb = $thumb } } catch { Write-Log "Thumbnail: $($_.Exception.Message)" }
      }
      $answer = Send-Watching $item
      if ($answer.thumb) { $video.thumbHash = $answer.thumb }
      elseif ($item.thumb) { $video.thumbTried = $false }
      if (-not $reported) { Write-Log "Watching: $($video.title) ($($video.channel))" }
      $reported = $true
      $lastSent = $now
      $video.sentPlaying = $m.playing
      $video.sentPosition = $m.position
      $video.sentRate = $m.rate
    }
  } catch {
    Write-Log "Error: $($_.Exception.Message)"
    # The website may be unreachable for a moment: send again on the next round.
    $lastSent = [datetime]::MinValue
  }
  Start-Sleep -Seconds 5
}
