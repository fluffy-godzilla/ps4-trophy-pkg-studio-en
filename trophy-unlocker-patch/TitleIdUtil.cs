// Intentionally has no namespace: it is in the global namespace, so Form1.cs can reference it
// from any namespace without needing to know the original project's namespace.
using System;

/// <summary>
/// The original tool hard-coded newpkgid as XDPX30000_00, causing all Unlockers to share a
/// Title ID; installing a second replaced the first. Derive a stable unique Title ID from
/// the game's Title ID instead.
///
/// Output must satisfy two constraints:
///   1. 9 characters (XXXX#####), because TITLE_ID in param.sfo has a fixed length of 9.
///   2. 12 bytes with the _00 suffix, matching "TITLEID_00" in nptitle.dat so ReplaceBytes
///      can replace it in place.
/// </summary>
internal static class TitleIdUtil
{
    private const string Prefix = "XDPX";

    /// <summary>Assigns a unique Title ID to a game (9 characters, without _00).</summary>
    public static string ForGame(string gameTitleId)
    {
        // For diagnostics: add unlocker.ini beside the exe with titleid=XDPX30000 to force this
        // value, equivalent to the original behavior where all Unlockers shared one ID, which
        // helps narrow down issues.
        string forced = ReadTitleIdOverride();
        if (!string.IsNullOrEmpty(forced))
            return forced;

        if (string.IsNullOrEmpty(gameTitleId))
            return Prefix + "30000";

        // FNV-1a 32-bit: the same game always produces the same value for reproducibility and diagnosis.
        uint h = 2166136261u;
        foreach (char c in gameTitleId.ToUpperInvariant())
        {
            h ^= c;
            h *= 16777619u;
        }

        uint n = h % 100000u;                  // 00000-99999, five decimal digits.
        return Prefix + n.ToString("D5");
    }

    private static string ReadTitleIdOverride()
    {
        try
        {
            string p = System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "unlocker.ini");
            if (!System.IO.File.Exists(p))
                return null;

            foreach (string line in System.IO.File.ReadAllLines(p))
            {
                string s = line.Trim();
                if (s.StartsWith("#") || s.Length == 0)
                    continue;
                int eq = s.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (s.Substring(0, eq).Trim().ToLowerInvariant() != "titleid")
                    continue;

                string v = s.Substring(eq + 1).Trim().ToUpperInvariant();
                if (v.Length == 9)
                    return v;
            }
        }
        catch
        {
            // Treat a read failure as if no value was configured.
        }
        return null;
    }

    /// <summary>Version with the _00 suffix, used when writing nptitle.dat.</summary>
    public static string ForGameNpTitle(string gameTitleId)
    {
        return ForGame(gameTitleId) + "_00";
    }

    /// <summary>
    /// Safe name for pkg filenames: keeps only ASCII letters/digits, spaces, hyphens, and underscores.
    ///
    /// Why Unicode is not used: the display name is stored in param.sfo TITLE (UTF-8 and correct
    /// in XMB), while filenames pass through the Windows filesystem, exFAT USB drive, and PS4
    /// installer. A non-ASCII filename may be rejected at the last step with an unhelpful
    /// "cannot install" message. Filenames are therefore ASCII and include the Title ID for
    /// uniqueness and traceability.
    /// </summary>
    public static string SafePkgName(string title, string titleId)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrEmpty(title))
        {
            foreach (char c in title)
            {
                if ((c >= '0' && c <= '9') ||
                    (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    c == ' ' || c == '-' || c == '_')
                {
                    sb.Append(c);
                }
                else if (char.IsWhiteSpace(c))
                {
                    sb.Append(' ');
                }
            }
        }

        string s = sb.ToString().Trim();
        while (s.Contains("  "))
            s = s.Replace("  ", " ");
        if (s.Length > 60)
            s = s.Substring(0, 60).Trim();
        if (s.Length == 0)
            s = "Unlocker";

        if (!string.IsNullOrEmpty(titleId))
            s = s + "_" + titleId;

        return s;
    }
}
