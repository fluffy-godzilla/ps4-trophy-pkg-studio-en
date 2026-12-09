using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;

namespace PkgStudio
{
    /// <summary>
    /// Runtime environment for orbis-pub-cmd.
    ///
    /// This tool requires sc.exe in the same directory (or ext\), otherwise it reports
    /// "The version of sc.exe is invalid or missing." sc.exe is included in the template's
    /// ext.zip, and community reports say related files must be in the ext folder.
    /// Therefore, ext.zip is extracted as-is (preserving its internal structure), and
    /// orbis-pub-cmd.exe is placed in both locations; runtime tries the root first, then ext\.
    /// </summary>
    internal static class Orbis
    {
        public static string EnsureTool(string templateDir, string workRoot)
        {
            string tools = Path.Combine(workRoot, "tools");
            Directory.CreateDirectory(tools);

            string src = Path.Combine(templateDir, "orbis-pub-cmd.exe");
            if (!File.Exists(src))
                src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "orbis-pub-cmd.exe");
            if (!File.Exists(src))
                throw new Exception("orbis-pub-cmd.exe not found (neither the template directory nor the exe directory contains it)");

            string exe = Path.Combine(tools, "orbis-pub-cmd.exe");
            if (!File.Exists(exe) || File.GetLastWriteTimeUtc(src) > File.GetLastWriteTimeUtc(exe))
                File.Copy(src, exe, true);

            string extDir = Path.Combine(tools, "ext");
            string marker = Path.Combine(tools, ".ext_ok");
            if (!File.Exists(marker))
            {
                string ext = Path.Combine(templateDir, "ext.zip");
                if (!File.Exists(ext))
                    ext = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ext.zip");

                if (File.Exists(ext))
                {
                    try
                    {
                        ZipFile.ExtractToDirectory(ext, tools);
                        File.WriteAllText(marker, DateTime.Now.ToString("s"));
                        Log.Write("Extracted ext.zip to " + tools
                            + " (ext subdirectory=" + Directory.Exists(extDir) + ")");
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Failed to extract ext.zip: " + ex.Message);
                    }
                }
                else
                {
                    Log.Write("Warning: ext.zip is missing from the template; sc.exe may be unavailable");
                }
            }

            // Place a copy in each location; runtime automatically chooses the working one.
            if (Directory.Exists(extDir))
            {
                string altExe = Path.Combine(extDir, "orbis-pub-cmd.exe");
                if (!File.Exists(altExe))
                {
                    try { File.Copy(exe, altExe, true); } catch { }
                }
            }

            return exe;
        }

        public static string Run(string exe, string args, string workDir)
        {
            string result = RunRaw(exe, args, workDir);

            // Typical symptom: sc.exe not found. Try the ext\ directory instead.
            if (result.IndexOf("sc.exe", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string alt = Path.Combine(workDir, "ext");
                string altExe = Path.Combine(alt, "orbis-pub-cmd.exe");
                if (Directory.Exists(alt) && File.Exists(altExe))
                {
                    Log.Write("First run reported an sc.exe issue; retrying from ext\\");
                    string second = RunRaw(altExe, args, alt);
                    Log.Write("Retry result: " + (string.IsNullOrEmpty(second) ? "(empty)" : second.Trim()));
                    return second;
                }
            }

            return result;
        }

        private static string RunRaw(string exe, string args, string workDir)
        {
            if (!File.Exists(exe))
                throw new Exception("orbis-pub-cmd.exe not found: " + exe);

            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = workDir;

            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                return o + e;
            }
        }
    }
}
