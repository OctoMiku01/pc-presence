using System;
using System.Reflection;
using System.Threading.Tasks;

namespace PcPresence;

/// <summary>Looks on GitHub whether there is a newer release. Only reads the public release list.</summary>
public static class Updates
{
    public const string Releases = "https://github.com/OctoMiku01/pc-presence/releases/latest";
    public const string Source = "https://github.com/OctoMiku01/pc-presence";
    private const string Api = "https://api.github.com/repos/OctoMiku01/pc-presence/releases/latest";
    /// <summary>GitHub is asked at most this often by itself.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

    public static string Installed
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>The newest release's version ("2.0.0", without the "v").</summary>
    public static async Task<string> LatestAsync()
    {
        var release = await Website.GetJsonAsync(Api).ConfigureAwait(false);
        string tag = release?["tag_name"]?.GetValue<string>() ?? throw new InvalidOperationException("No release found");
        return tag.TrimStart('v');
    }

    /// <summary>Whether version a is newer than b ("2.10.0" > "2.9.1").</summary>
    public static bool Newer(string a, string b)
    {
        static int[] Parts(string s) => Array.ConvertAll(s.Split('.', '-'), p => int.TryParse(new string(p.TakeDigits()), out int n) ? n : 0);
        int[] x = Parts(a), y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int p = i < x.Length ? x[i] : 0, q = i < y.Length ? y[i] : 0;
            if (p != q) return p > q;
        }
        return false;
    }

    private static char[] TakeDigits(this string s)
    {
        int n = 0;
        while (n < s.Length && char.IsDigit(s[n])) n++;
        return s[..n].ToCharArray();
    }
}
