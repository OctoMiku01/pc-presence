# Stops a running pc-presence and clears the "Watching" row on the website right away
# (otherwise it disappears on its own after 3 minutes).
$ErrorActionPreference = 'Stop'
$running = @(Get-CimInstance Win32_Process -Filter "Name = 'powershell.exe'" |
  Where-Object { $_.CommandLine -like '*pc-presence.ps1*' -and $_.ProcessId -ne $PID })
foreach ($p in $running) { Stop-Process -Id $p.ProcessId -Force }
Write-Host $(if ($running.Count) { "Stopped pc-presence." } else { "pc-presence was not running." })

try {
  $config = Get-Content (Join-Path $PSScriptRoot 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
  $device = if ($config.device) { [string]$config.device } else { 'pc' }
  $body = [System.Text.Encoding]::UTF8.GetBytes((@{ device = $device; item = $null } | ConvertTo-Json -Compress))
  Invoke-RestMethod -Method Post -Uri "$(([string]$config.site.url).TrimEnd('/'))/api/watching" -Body $body -TimeoutSec 15 `
    -ContentType 'application/json; charset=utf-8' -UserAgent 'pc-presence' -Headers @{ Authorization = "Bearer $($config.site.token)" } | Out-Null
  Write-Host "Website told."
} catch {
  Write-Host "Could not tell the website: $($_.Exception.Message)"
}
