using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// orbis-pub-cmd is an older ANSI tool that is sensitive to two path types:
    ///   1) UNC paths \\host\share\... — its parsing of "pkg:internal path" is confused by the colon,
    ///      resulting in "in_path or out_path is invalid".
    ///   2) Directories with non-ASCII names — these require 8.3 short names.
    /// These operations only change how the same file is referenced; no data is copied.
    /// </summary>
    internal static class PathHelper
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint bufferLength);

        private static readonly List<string> MappedDrives = new List<string>();

        static PathHelper()
        {
            // Remove the temporary drive mapping when the program exits.
            AppDomain.CurrentDomain.ProcessExit += delegate { UnmapAll(); };
        }

        public static bool IsUnc(string p)
        {
            return p != null && p.StartsWith("\\\\", StringComparison.Ordinal);
        }

        public static bool HasNonAscii(string p)
        {
            if (p == null) return false;
            foreach (char c in p)
                if (c > 127)
                    return true;
            return false;
        }

        /// <summary>
        /// Rewrites the path in a form accepted by Orbis. The returned path points to the same file;
        /// its contents are unchanged. 'how' describes the transformation for the log.
        /// </summary>
        public static string ForOrbis(string pkgPath, out string how)
        {
            how = "unchanged";
            // Already a regular ASCII path; use it directly.
            if (!IsUnc(pkgPath) && !HasNonAscii(pkgPath))
                return pkgPath;

            string current = pkgPath;

            // Step 1: UNC → drive letter (removes the \\host\share prefix and avoids the colon issue).
            if (IsUnc(current))
            {
                string mapped = TryMapToDrive(current);
                if (mapped != null)
                {
                    current = mapped;
                    how = "drive mapping";
                }
            }

            // Step 2: non-ASCII path → 8.3 short name (all ASCII).
            if (HasNonAscii(current))
            {
                string sh = TryShortPath(current);
                if (sh != null)
                {
                    current = sh;
                    how = how == "drive mapping" ? "drive mapping + short path" : "short path";
                }
            }

            return current;
        }

        /// <summary>\\host\share\a\b.pkg → Z:\a\b.pkg (temporary mapping, removed on exit)</summary>
        private static string TryMapToDrive(string unc)
        {
            try
            {
                string body = unc.Substring(2);
                int sep = body.IndexOf('\\');
                if (sep < 0)
                    return null;

                int sep2 = body.IndexOf('\\', sep + 1);
                string share = @"\\" + (sep2 < 0 ? body : body.Substring(0, sep2));
                string rest = sep2 < 0 ? "" : body.Substring(sep2);

                string letter = null;
                foreach (char c in "ZYXWVUTSRQPON")
                {
                    string cand = c + ":";
                    if (!Directory.Exists(cand + "\\"))
                    {
                        letter = cand;
                        break;
                    }
                }
                if (letter == null)
                    return null;

                string args = "use " + letter + " \"" + share + "\" /persistent:no";
                string outp = RunCmd(args);
                if (outp == null || !Directory.Exists(letter + "\\"))
                {
                    Log.Write("Drive mapping failed: " + share + " -> " + letter + " : " + (outp ?? "(no output)"));
                    return null;
                }

                if (!MappedDrives.Contains(letter))
                    MappedDrives.Add(letter);

                string result = letter + rest;
                Log.Write("Temporarily mapped " + letter + " -> " + share + " (removed on exit)");
                Log.Write("Path rewritten: " + unc + "  ->  " + result);
                return result;
            }
            catch (Exception ex)
            {
                Log.Write("Drive mapping exception: " + ex.Message);
                return null;
            }
        }

        /// <summary>Gets the 8.3 short name and requires the result to be all ASCII.</summary>
        private static string TryShortPath(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                StringBuilder sb = new StringBuilder(1024);
                uint n = GetShortPathNameW(path, sb, (uint)sb.Capacity);
                if (n == 0 || n >= sb.Capacity)
                    return null;

                string s = sb.ToString();
                if (HasNonAscii(s) || s.IndexOf('~') < 0)
                    return null;

                return File.Exists(s) ? s : null;
            }
            catch
            {
                return null;
            }
        }

        private static string RunCmd(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c net " + args);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;

                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    string all = (o + " " + e).Trim();
                    return p.ExitCode == 0 ? all : (all.Length > 0 ? all : null);
                }
            }
            catch
            {
                return null;
            }
        }

        private static void UnmapAll()
        {
            foreach (string d in MappedDrives)
            {
                try { RunCmd("use " + d + " /delete /y"); }
                catch { }
            }
            MappedDrives.Clear();
        }
    }
}
