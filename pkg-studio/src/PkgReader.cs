using System;
using System.Diagnostics;
using System.IO;

namespace PkgStudio
{
    internal static class PkgReader
    {
        private const string Zeros = "00000000000000000000000000000000";

        /// <summary>Imports a pkg file: reads only param.sfo if possible and fetches the remaining files before packaging.</summary>
        public static GameItem FromPkg(string pkgPath, string templateDir, string workRoot)
        {
            if (!File.Exists(pkgPath))
                throw new Exception("File does not exist: " + pkgPath);

            FileInfo fi = new FileInfo(pkgPath);
            string work = Path.Combine(workRoot, "pkgcache", CacheKey(pkgPath, fi));

            string exe = Orbis.EnsureTool(templateDir, workRoot);
            string tools = Path.GetDirectoryName(exe);

            Log.Write("Importing pkg: " + pkgPath + "  (" + (fi.Length / 1024 / 1024) + " MB)");

            // Read in place, without copying. Rewrite UNC paths and non-ASCII directories in a form accepted by Orbis (drive mapping / 8.3 short name).
            string how;
            string srcPkg = PathHelper.ForOrbis(pkgPath, out how);
            if (how != "unchanged")
                Log.Write("Path handling (" + how + "): " + srcPkg);

            Stopwatch watch = Stopwatch.StartNew();
            string sfoPath = FindFile(work, "param.sfo");

            if (sfoPath != null)
            {
                Log.Write("Cache hit: " + work);
            }
            else
            {
                if (!Directory.Exists(work))
                    Directory.CreateDirectory(work);

                // Files in sce_sys (param.sfo / nptitle.dat / npbind.dat / trophy) are pkg entries.
                // During full extraction they go to Sc0; Image0 contains the game content in PFS.
                // Try Sc0 first to avoid reading the entire PFS for a small file.
                string[] fileSels = new string[]
                {
                    ":Sc0/sce_sys/param.sfo",
                    ":sce_sys/param.sfo",
                    ":Image0/sce_sys/param.sfo"
                };
                sfoPath = TrySelectors(exe, tools, srcPkg, work, fileSels, "file", watch);

                // 2) Get the entire sce_sys directory.
                if (sfoPath == null)
                {
                    string[] dirSels = new string[]
                    {
                        ":Sc0/sce_sys",
                        ":sce_sys",
                        ":Image0/sce_sys"
                    };
                    sfoPath = TrySelectors(exe, tools, srcPkg, work, dirSels, "dir", watch);
                }

                // 3) Fall back to the entire package last (slow, especially on a network drive).
                if (sfoPath == null)
                {
                    Log.Write("Selective extraction unavailable; falling back to full extraction (" + (fi.Length / 1024 / 1024) + " MB; this may take a while)");
                    CheckSpace(work, fi.Length + 64L * 1024 * 1024);
                    watch.Restart();

                    string sub = Path.Combine(work, "full");
                    string outText = Orbis.Run(exe,
                        "img_extract --passcode " + Zeros + " \"" + srcPkg + "\" \"" + sub + "\"", tools);

                    Log.Write("Full extraction took " + watch.ElapsedMilliseconds + " ms; extracted files: " + CountFiles(sub));
                    sfoPath = FindFile(work, "param.sfo");

                    if (sfoPath == null)
                    {
                        try { Directory.Delete(work, true); } catch { }
                        throw new Exception("param.sfo not found after extraction.\r\n"
                            + "Retail packages cannot be extracted without a passcode; only fpkg files can be imported.\r\n\r\n"
                            + "orbis-pub-cmd output:\r\n" + Trim(outText));
                    }
                }
            }

            GameItem it = new GameItem();
            it.Source = "PKG";
            it.Origin = pkgPath;
            it.CacheDir = work;
            it.Param = File.ReadAllBytes(sfoPath);
            it.Title = Sfo.Get(it.Param, "TITLE");
            it.TitleId = Sfo.Get(it.Param, "TITLE_ID");
            it.ContentId = Sfo.Get(it.Param, "CONTENT_ID");
            it.Category = Sfo.Get(it.Param, "CATEGORY");
            it.AppVer = Sfo.Get(it.Param, "APP_VER");
            it.Kind = GameItem.KindOf(it.Category);

            // Search the entire cache by filename; do not assume the files share a directory (Sc0 / Image0 are separate).
            it.Nptitle = ReadFirst(work, "nptitle.dat");
            it.Npbind = ReadFirst(work, "npbind.dat");
            it.Trophy = ReadFirst(work, "trophy*.trp");   // Do not assume trophy00; some packages start at 01/02.

            Log.Write("Import result (" + watch.ElapsedMilliseconds + " ms): " + it.Title + " / " + it.TitleId
                + " / " + it.Category
                + " / nptitle=" + (it.Nptitle == null ? "none" : it.Nptitle.Length + "B")
                + " / npbind=" + (it.Npbind == null ? "none" : it.Npbind.Length + "B")
                + " / trophy=" + (it.Trophy == null ? "none" : it.Trophy.Length + "B"));

            return it;
        }

        /// <summary>Completes nptitle / npbind / trophy before packaging (import may have read only param.sfo).</summary>
        public static void EnsureFiles(GameItem it, string templateDir, string workRoot, Action<string> log)
        {
            if (it.FilesLoaded)
                return;

            string work = it.CacheDir;
            if (string.IsNullOrEmpty(work))
            {
                FileInfo fi = new FileInfo(it.Origin);
                work = Path.Combine(workRoot, "pkgcache", CacheKey(it.Origin, fi));
                it.CacheDir = work;
            }

            string exe = Orbis.EnsureTool(templateDir, workRoot);
            string tools = Path.GetDirectoryName(exe);

            // Read the original in place without copying (packages may be tens of GB). Rewrite the path as required by Orbis.
            string how;
            string srcPkg = PathHelper.ForOrbis(it.Origin, out how);
            if (how != "unchanged")
                Log.Write("Path handling (" + how + "): " + srcPkg);

            if (!Directory.Exists(work))
                Directory.CreateDirectory(work);

            string lastExtractOutput = null;

            // Fetch missing files from the relevant package directories, stopping once found.
            // Never default to full extraction: a 600 MB package can take tens of seconds to
            // minutes to extract, while sce_sys is only a few MB.
            if (!AllFilesPresent(work))
            {
                log("Fetching missing files for " + it.TitleId + "...");
                // Sc0 = pkg entries (files in sce_sys are here), Image0 = PFS contents.
                string[] dirSels = new string[]
                {
                    ":Sc0/sce_sys",
                    ":Image0/sce_sys",
                    ":sce_sys"
                };

                foreach (string sel in dirSels)
                {
                    if (AllFilesPresent(work))
                        break;

                    Stopwatch w = Stopwatch.StartNew();
                    string outText = RunExtract(exe, tools, srcPkg, work, sel, "need", w);

                    if (lastExtractOutput == null && FindFile(work, "param.sfo") == null)
                        lastExtractOutput = outText;
                }

                // If trophy is still missing, try the file separately (some packages have it as a standalone entry).
                if (ReadFirst(work, "trophy*.trp") == null)
                {
                    string[] trophySels = new string[]
                    {
                        ":Sc0/sce_sys/trophy/trophy00.trp",
                        ":Image0/sce_sys/trophy/trophy00.trp",
                        ":sce_sys/trophy/trophy00.trp",
                        ":Sc0/sce_sys/trophy/trophy01.trp",
                        ":Image0/sce_sys/trophy/trophy01.trp",
                        ":sce_sys/trophy/trophy01.trp"
                    };
                    Stopwatch w = Stopwatch.StartNew();
                    foreach (string sel in trophySels)
                    {
                        if (ReadFirst(work, "trophy*.trp") != null)
                            break;
                        RunExtract(exe, tools, srcPkg, work, sel, "trp", w);
                    }
                }

                // Only perform full extraction if all previous attempts failed (slowest; last resort).
                if (!AllFilesPresent(work))
                {
                    Log.Write("Could not collect all files from individual directories; falling back to full extraction: " + srcPkg);
                    long need = new FileInfo(srcPkg).Length;
                    CheckSpace(work, need + 64L * 1024 * 1024);

                    string sub = Path.Combine(work, "full");
                    Stopwatch w = Stopwatch.StartNew();
                    string outText = Orbis.Run(exe,
                        "img_extract --passcode " + Zeros + " \"" + srcPkg + "\" \"" + sub + "\"", tools);
                    Log.Write("Full extraction took " + w.ElapsedMilliseconds + " ms; extracted " + CountFiles(sub) + " files");
                    lastExtractOutput = outText;
                }
            }

            string sfoPath = FindFile(work, "param.sfo");
            if (sfoPath == null)
            {
                throw new Exception("param.sfo still not found after extraction.\r\n"
                    + "1) This may not be an fpkg (retail packages cannot be extracted without a passcode).\r\n"
                    + "2) Orbis may be unable to open this path (network share \\\\host\\... or a non-ASCII path).\r\n"
                    + "   There is no need to copy the entire package; map a drive with net use (e.g. Z:) and open it from Z:\\ instead.\r\n"
                    + "3) There may not be enough disk space; current cache directory: " + work + "\r\n\r\n"
                    + "orbis-pub-cmd output:\r\n" + Trim(lastExtractOutput));
            }

            if (it.Param == null)
                it.Param = File.ReadAllBytes(sfoPath);

            it.Nptitle = ReadFirst(work, "nptitle.dat");
            it.Npbind = ReadFirst(work, "npbind.dat");
            it.Trophy = ReadFirst(work, "trophy*.trp");   // Do not assume trophy00; some packages start at 01/02.

            if (it.Npbind == null) throw new Exception("npbind.dat is missing from the package");
            if (it.Nptitle == null) throw new Exception("nptitle.dat is missing from the package");
            // trophy is optional: packages without trophyNN.trp use no-trophy-trp (relying on existing console definitions).
            log("Completed files for " + it.TitleId);
        }

        /// <summary>Checks whether all four files (param.sfo / nptitle / npbind / trophy) are in the cache.</summary>
        private static bool AllFilesPresent(string work)
        {
            return FindFile(work, "param.sfo") != null
                && FindFile(work, "nptitle.dat") != null
                && FindFile(work, "npbind.dat") != null
                && FindFile(work, "trophy*.trp") != null;
        }

        private static byte[] ReadFirst(string root, string name)
        {
            string p = FindFile(root, name);
            return p != null ? File.ReadAllBytes(p) : null;
        }

        /// <summary>Extracts selected content using the selector and returns Orbis output text.</summary>
        private static string RunExtract(string exe, string tools, string pkgPath, string work,
                                         string selector, string tag, Stopwatch watch)
        {
            string sub = Path.Combine(work, tag + "_" + SafeName(selector));
            if (!Directory.Exists(sub))
                Directory.CreateDirectory(sub);

            watch.Restart();
            string outText;
            try
            {
                outText = Orbis.Run(exe,
                    "img_extract --passcode " + Zeros + " \"" + pkgPath + selector + "\" \"" + sub + "\"", tools);
            }
            catch (Exception ex)
            {
                Log.Write("Selective extraction of " + selector + " threw an exception: " + ex.Message);
                return ex.Message;
            }

            int files = CountFiles(sub);
            Log.Write("Selective extraction of " + selector + " took " + watch.ElapsedMilliseconds + " ms; extracted "
                + files + " files");

            if (files == 0)
            {
                string o = (outText ?? "").Trim();
                if (o.Length > 0)
                    Log.Write("  Orbis output: " + (o.Length > 300 ? o.Substring(0, 300) : o));
                else
                    Log.Write("  Orbis produced no output; usually it could not open the package (network path / non-ASCII path / permissions).");

                if (o.IndexOf("in_path or out_path is invalid", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Log.Write("  → This 'package path + internal selector' combination was not accepted; trying full extraction.");
                    Log.Write("     Input: " + pkgPath + selector);
                }
            }

            return outText;
        }

        private static string SafeName(string selector)
        {
            char[] bad = new char[] { ':', '/', '\\', '*', '?', '"', '<', '>', '|' };
            string s = selector;
            foreach (char c in bad)
                s = s.Replace(c, '_');
            return s.Trim('_');
        }

        private static string TrySelectors(string exe, string tools, string pkgPath, string work,
                                          string[] selectors, string tag, Stopwatch watch)
        {
            foreach (string sel in selectors)
            {
                string sfo = FindFile(work, "param.sfo");
                if (sfo != null)
                    return sfo;

                RunExtract(exe, tools, pkgPath, work, sel, tag, watch);
            }
            return FindFile(work, "param.sfo");
        }

        private static int CountFiles(string dir)
        {
            try
            {
                return Directory.Exists(dir)
                    ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length
                    : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>Cache key: path + size + modification time. Replacing the package or changing the file invalidates it.</summary>
        private static string CacheKey(string path, FileInfo fi)
        {
            uint h = 2166136261u;
            foreach (char c in path.ToLowerInvariant())
            {
                h ^= c;
                h *= 16777619u;
            }
            return h.ToString("x8") + "_" + fi.Length.ToString("x") + "_" + fi.LastWriteTimeUtc.Ticks.ToString("x");
        }

        private static string Trim(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(no output)";
            return s.Length > 1200 ? s.Substring(0, 1200) : s;
        }

        /// <summary>Check available space before full extraction; otherwise Orbis fails silently.</summary>
        private static void CheckSpace(string dir, long needBytes)
        {
            string root;
            long free;

            try
            {
                root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (string.IsNullOrEmpty(root))
                    return;

                free = new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception ex)
            {
                // Failure to get disk information should not block the workflow; log it and continue.
                Log.Write("Failed to read disk space; skipping check: " + ex.Message);
                return;
            }

            Log.Write("Cache drive " + root + " has " + (free / 1024 / 1024) + " MB available; approximately "
                + (needBytes / 1024 / 1024) + " MB");

            if (free < needBytes)
            {
                throw new Exception("Not enough disk space: full extraction needs approximately "
                    + (needBytes / 1024 / 1024) + " MB, but cache drive " + root + " has only "
                    + (free / 1024 / 1024) + " MB available.\r\n"
                    + "Free up space or move the system temporary directory to a larger drive and try again.");
            }
        }

        public static string Orb(string exe, string args, string workDir)
        {
            return Orbis.Run(exe, args, workDir);
        }

        public static string FindFile(string root, string name)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return null;

            string[] direct = Directory.GetFiles(root, name, SearchOption.AllDirectories);
            return direct.Length > 0 ? direct[0] : null;
        }

        public static string FindDir(string root, string name)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return null;

            string[] direct = Directory.GetDirectories(root, name, SearchOption.AllDirectories);
            return direct.Length > 0 ? direct[0] : null;
        }

    }
}
