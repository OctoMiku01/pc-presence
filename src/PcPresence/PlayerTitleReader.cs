using System;
using System.Collections.Generic;
using System.Linq;

namespace PcPresence;

/// <summary>
/// Extracts show/episode titles from browser or app window titles for streaming services where
/// Windows' media controls only report the generic service name (e.g. "Prime Video", "Disney+",
/// "Crunchyroll"). Lightweight string matching only; Netflix keeps its dedicated NetflixReader.
/// </summary>
public static class PlayerTitleReader
{
    private static readonly string[] Services =
    {
        "Prime Video",
        "Amazon Prime Video",
        "Disney+",
        "Crunchyroll",
    };

    private static readonly string[] BrowserSuffixes =
    {
        " - Google Chrome",
        " - Microsoft Edge",
        " - Mozilla Firefox",
        " - Firefox",
        " - Vivaldi",
        " - Brave",
        " - Opera",
        " - Opera GX",
        " - Zen Browser",
        " - LibreWolf",
        " - Arc",
        " - Chromium",
        " - Floorp",
        " - Waterfox",
    };

    /// <summary>True when the SMTC title literally matches one of the supported generic service names.</summary>
    public static bool Applies(string title) => MatchService(title) != null;

    /// <summary>Returns the canonical service name if <paramref name="title"/> matches, else null.</summary>
    public static string? MatchService(string title)
    {
        string trimmed = title.Trim();
        foreach (string s in Services)
        {
            if (string.Equals(trimmed, s, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return null;
    }

    /// <summary>
    /// Looks through open window titles for one matching the service name and strips browser and
    /// service suffixes to recover the playing title. Returns null if no clear title is found.
    /// </summary>
    public static (string Title, string Channel)? Extract(string smtcTitle, IEnumerable<string> windows)
    {
        string? service = MatchService(smtcTitle);
        if (service == null) return null;

        // Match both "Prime Video" and "Amazon Prime Video" tokens for Prime.
        string[] tokens = service.Contains("Prime Video", StringComparison.OrdinalIgnoreCase)
            ? new[] { "Amazon Prime Video", "Prime Video" }
            : new[] { service };

        foreach (string raw in windows)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string candidate = StripBrowserSuffix(raw.Trim());

            foreach (string token in tokens)
            {
                if (TryStripService(candidate, token, out string extracted))
                {
                    // Skip boilerplate titles like "Watch", "Home", or the service name itself.
                    if (extracted.Length >= 2 && extracted.Length <= 200
                        && !string.Equals(extracted, token, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(extracted, service, StringComparison.OrdinalIgnoreCase)
                        && !IsGenericLabel(extracted))
                    {
                        return (extracted, service);
                    }
                }
            }
        }
        return null;
    }

    private static string StripBrowserSuffix(string title)
    {
        // Remove private/incognito suffixes commonly appended after browser name.
        string s = title;
        foreach (string marker in new[] { " — Private Browsing", " - InPrivate", " - Incognito", " - Private" })
        {
            if (s.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                s = s[..^marker.Length].TrimEnd();
        }
        foreach (string suffix in BrowserSuffixes)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^suffix.Length].TrimEnd();
                break;
            }
        }
        return s;
    }

    private static bool TryStripService(string candidate, string service, out string extracted)
    {
        extracted = "";
        string[] separators = { " - ", " | ", " — ", " – ", ": " };

        // Suffix pattern: "<Show> - Prime Video", "<Show> | Disney+"
        foreach (string sep in separators)
        {
            string tail = sep + service;
            if (candidate.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
            {
                extracted = candidate[..^tail.Length].Trim();
                // Crunchyroll sometimes uses "Watch <Show> on Crunchyroll"
                if (extracted.StartsWith("Watch ", StringComparison.OrdinalIgnoreCase) && extracted.Length > 6)
                    extracted = extracted[6..].Trim();
                return extracted.Length > 0;
            }
        }

        // Prefix pattern: "Prime Video: <Show>", "Disney+ | <Show>"
        foreach (string sep in separators)
        {
            string head = service + sep;
            if (candidate.StartsWith(head, StringComparison.OrdinalIgnoreCase))
            {
                extracted = candidate[head.Length..].Trim();
                return extracted.Length > 0;
            }
        }

        // Crunchyroll pattern: "<Show> - Watch on Crunchyroll" or "Watch <Show> on Crunchyroll"
        if (service.Equals("Crunchyroll", StringComparison.OrdinalIgnoreCase))
        {
            const string watchSuffix = " - Watch on Crunchyroll";
            if (candidate.EndsWith(watchSuffix, StringComparison.OrdinalIgnoreCase))
            {
                extracted = candidate[..^watchSuffix.Length].Trim();
                return extracted.Length > 0;
            }
            const string watchOnSuffix = " on Crunchyroll";
            if (candidate.StartsWith("Watch ", StringComparison.OrdinalIgnoreCase)
                && candidate.EndsWith(watchOnSuffix, StringComparison.OrdinalIgnoreCase)
                && candidate.Length > 6 + watchOnSuffix.Length)
            {
                extracted = candidate[6..^watchOnSuffix.Length].Trim();
                return extracted.Length > 0;
            }
        }

        // Prime Video pattern: "Watch <Show> | Prime Video" (already handled above) or "Prime Video - Watch <Show>"
        return false;
    }

    private static bool IsGenericLabel(string s) =>
        s.Equals("Home", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Watch", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Browse", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Menu", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Search", StringComparison.OrdinalIgnoreCase)
        || s.Equals("My List", StringComparison.OrdinalIgnoreCase)
        || s.Equals("Welcome", StringComparison.OrdinalIgnoreCase);
}
