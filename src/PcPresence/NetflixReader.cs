using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace PcPresence;

/// <summary>
/// Netflix tells the Windows media controls only "Netflix", in its app and in browsers alike. The
/// player shows the title in its controls, though, and those can be read like a screen reader does
/// (UI Automation): the series, "Flg. 1" and the episode's title, or just the film's title.
/// The controls are there while paused or while the mouse moves; the last title read is kept
/// for the time in between.
/// </summary>
public sealed class NetflixReader
{
    public const string Name = "Netflix";

    private static readonly Regex Time = new(@"^-?\d+(:\d\d)+$");
    private (string Title, string Channel)? last;
    private DateTime lastLook = DateTime.MinValue;

    /// <summary>Whether a media session's title is just Netflix'.</summary>
    public static bool Applies(string title) => title == Name;

    /// <summary>Series (or film) and episode; the last ones read when the controls are hidden.</summary>
    public (string Title, string Channel)? Current()
    {
        // Reading the tree takes a moment: while the title is known, every 15 s is enough.
        if (last != null && (DateTime.UtcNow - lastLook).TotalSeconds < 15) return last;
        lastLook = DateTime.UtcNow;
        try
        {
            if (Read() is { } found) last = found;
        }
        catch (Exception e)
        {
            Log.Write($"Netflix title: {e.Message}");
        }
        return last;
    }

    /// <summary>Forgets the title (Netflix is gone from the media controls).</summary>
    public void Reset()
    {
        last = null;
        lastLook = DateTime.MinValue;
    }

    private static (string, string)? Read()
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string window = p.MainWindowTitle;
                // The app ("Netflix") and browser tabs ("Netflix - Vivaldi").
                if (window != Name && !window.StartsWith(Name + " - ")) continue;
                var player = Find(AutomationElement.FromHandle(p.MainWindowHandle), "watch-video");
                if (player != null && TitleIn(player) is { } found) return found;
            }
            catch (Exception e) when (e is InvalidOperationException or ElementNotAvailableException) { }
            finally { p.Dispose(); }
        }
        return null;
    }

    // The raw view: FindFirst and the control view leave out the web page in Chromium windows.
    private static readonly TreeWalker Walker = TreeWalker.RawViewWalker;

    private static AutomationElement? Find(AutomationElement root, string className)
    {
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (e.Current.ClassName == className) return e;
            for (var c = Walker.GetFirstChild(e); c != null; c = Walker.GetNextSibling(c)) stack.Push(c);
        }
        return null;
    }

    /// <summary>
    /// The title is the one group of texts that is no time: "Series", "Flg. 1", "Episode" (or the
    /// film alone). Netflix' class names are generated, so the shape is all there is to go by.
    /// </summary>
    private static (string, string)? TitleIn(AutomationElement player)
    {
        var walker = Walker;
        var stack = new Stack<AutomationElement>();
        stack.Push(player);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            var texts = new List<string>();
            bool onlyTexts = true;
            var children = new List<AutomationElement>();
            for (var c = walker.GetFirstChild(e); c != null; c = walker.GetNextSibling(c))
            {
                children.Add(c);
                if (c.Current.ControlType == ControlType.Text) texts.Add(c.Current.Name.Trim());
                else onlyTexts = false;
            }
            if (onlyTexts && texts.Count > 0 && e != player && !texts.Exists(t => t.Length == 0 || Time.IsMatch(t)))
                return (texts[0], string.Join(": ", texts.GetRange(1, texts.Count - 1)));
            for (int i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
        }
        return null;
    }
}
