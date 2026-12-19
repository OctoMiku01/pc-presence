using System;
using System.IO;

namespace PcPresence;

/// <summary>pc-presence.log next to the exe; kept short (starts over at 512 KB).</summary>
public static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "pc-presence.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > 512 * 1024) file.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
