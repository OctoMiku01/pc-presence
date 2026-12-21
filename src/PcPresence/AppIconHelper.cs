using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace PcPresence;

/// <summary>
/// Resolves readable app names and executable icons for Windows SMTC app IDs.
/// Icons are extracted safely from running processes, converted to frozen BitmapSources, and cached.
/// </summary>
public static class AppIconHelper
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, BitmapSource> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A readable name for the app id Windows reports: "msedge.exe" → "Microsoft Edge",
    /// "Vivaldi.ABC…" → "Vivaldi", "SpotifyAB.SpotifyMusic_…!Spotify" → "Spotify".
    /// </summary>
    public static string AppName(string id)
    {
        string s = CleanStem(id);
        string known = s.ToLowerInvariant() switch
        {
            "msedge" => "Microsoft Edge",
            "chrome" => "Google Chrome",
            "firefox" or "308046b0af4a39cb" => "Firefox",
            "brave" => "Brave",
            "opera" => "Opera",
            "vivaldi" => "Vivaldi",
            "zen" => "Zen Browser",
            "librewolf" => "LibreWolf",
            "arc" => "Arc",
            "vlc" => "VLC",
            "mpv" => "mpv",
            "mpc-hc64" or "mpc-hc" => "MPC-HC",
            "mpc-be64" or "mpc-be" => "MPC-BE",
            "netflix" => "Netflix",
            "primevideo" => "Prime Video",
            "disney" => "Disney+",
            "spotify" => "Spotify",
            "musicbee" => "MusicBee",
            "foobar2000" => "foobar2000",
            "aimp" => "AIMP",
            "tidal" => "TIDAL",
            "microsoft.zunevideo" => "Movies & TV",
            "microsoft.zunemusic" => "Media Player",
            _ => "",
        };
        if (known.Length > 0) return known;
        return s.Length == 0 ? id : s;
    }

    private static string CleanStem(string id)
    {
        string s = id;
        int bang = s.LastIndexOf('!');
        if (bang >= 0) s = s[(bang + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        // Store apps and browser profiles: "Vivaldi.ABC…", "MSEdge._/C:/…".
        int dot = s.IndexOf('.');
        if (dot > 0 && !s.StartsWith("microsoft.zune", StringComparison.OrdinalIgnoreCase)) s = s[..dot];
        return s;
    }

    /// <summary>Gets a cached executable icon for the app id, or null if currently unavailable.</summary>
    public static BitmapSource? GetIcon(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        lock (Gate)
        {
            if (Cache.TryGetValue(appId, out var cached)) return cached;
        }

        BitmapSource? icon = TryExtract(appId);
        if (icon != null)
        {
            lock (Gate)
            {
                Cache[appId] = icon;
            }
        }
        return icon;
    }

    private static BitmapSource? TryExtract(string appId)
    {
        // Direct existing exe path (rare, but possible).
        if (File.Exists(appId) && appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return ExtractFromFile(appId);

        string stem = CleanStem(appId);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(stem))
        {
            if (stem.Equals("308046b0af4a39cb", StringComparison.OrdinalIgnoreCase))
                candidates.Add("firefox");
            else
                candidates.Add(stem);
        }
        // Also try full segment before ".exe" if different (e.g. "mpc-hc64").
        string beforeExe = appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? appId[..^4] : appId;
        if (!string.IsNullOrWhiteSpace(beforeExe) && !beforeExe.Contains('!') && !beforeExe.Equals(stem, StringComparison.OrdinalIgnoreCase))
            candidates.Add(beforeExe);

        foreach (string name in candidates)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); }
            catch (Exception) { continue; }

            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        string? exe = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                        {
                            var bmp = ExtractFromFile(exe);
                            if (bmp != null) return bmp;
                        }
                    }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException) { }
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return null;
    }

    private static BitmapSource? ExtractFromFile(string path)
    {
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(24, 24));
            source.Freeze();
            return source;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
