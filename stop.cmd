@echo off
rem Stops a running pc-presence and clears the "Watching" row on the website.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0stop.ps1"
rem Keep the window open briefly after a double-click so the result can be read.
ping -n 4 127.0.0.1 >nul
