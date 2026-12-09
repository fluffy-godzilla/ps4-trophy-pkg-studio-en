using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace PkgStudio
{
    /// <summary>
    /// Scans installed games over the PS4's FTP (built into GoldHEN, port 2121).
    ///
    /// Three key speed improvements:
    ///  1. Directory names under appmeta are Title IDs; filter by CUS prefix first instead of
    ///     downloading param.sfo for many NPXS system applications.
    ///  2. Download param.sfo concurrently (sequential downloads took a long time for hundreds of games).
    ///  3. Reduce timeout from 20s to 12s and retries from 3 to 2; failed small-file requests
    ///     usually indicate that the file is absent.
    /// </summary>
    internal static class FtpSource
    {
        private static readonly string[] Dirs = new string[]
        {
            // Only system_data/priv/appmeta contains flat param.sfo/nptitle/npbind files;
            // user/appmeta contains display assets such as icon0/pic1. If its SFO cannot be read,
            // the item is logged as skipped.
            "system_data/priv/appmeta/",
            // Metadata for external-drive games is under the internal drive's external
            // subdirectory (178 entries were observed, also containing param.sfo).
            // "external" does not start with CUS/XDPX, so it must be LISTed as a separate root;
            // otherwise the entire set of external-drive games is missed.
            "system_data/priv/appmeta/external/",
            "user/appmeta/",
            // Testing found mnt/ext0/user/appmeta/ empty and without SFO; it was removed.
            "mnt/ext1/user/appmeta/",
            "mnt/usb0/user/appmeta/",
            "mnt/usb1/user/appmeta/"
        };

        private const int Parallelism = 8;
        private const int TimeoutMs = 12000;

        public static List<GameItem> Scan(string host, Action<string> log)
        {
            ServicePointManager.DefaultConnectionLimit = 32;

            string root = "ftp://" + host + ":2121/";
            List<GameItem> list = new List<GameItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object gate = new object();

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

            foreach (string d in Dirs)
            {
                string url = root + d;
                List<string> names;
                try
                {
                    names = ListDirs(url);
                }
                catch (Exception ex)
                {
                    log("Directory unavailable " + d + " : " + ex.Message);
                    continue;
                }

                // Directory name is the Title ID. CUS prefix = base game;
                // XDPX prefix = a previously generated unlocker. Its appmeta contains param.sfo /
                // nptitle / npbind; NPWR in npbind points to the original game's trophy set, and
                // TRP can be fetched from conf/<NPWR>/. Thus, a legacy unlocker can be used
                // directly as an extraction source for a new package, even if the original PKG is gone.
                List<string> targets = new List<string>();
                foreach (string n in names)
                {
                    if (n.Length < 4)
                        continue;
                    bool cand = n.StartsWith("CUS", StringComparison.OrdinalIgnoreCase)
                             || n.StartsWith("XDPX", StringComparison.OrdinalIgnoreCase);
                    if (!cand)
                        continue;
                    targets.Add(n);
                }

                log("Directory " + d + ": " + names.Count + " entries, " + targets.Count + " with CUS/XDPX prefix");

                Parallel.ForEach(targets,
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism },
                    n =>
                    {
                        try
                        {
                            byte[] param = Download(url + n + "/param.sfo");
                            if (param == null || param.Length == 0)
                                throw new Exception("Could not retrieve param.sfo");

                            GameItem it = new GameItem();
                            it.Source = "FTP";
                            it.Origin = url + n;
                            it.RootUrl = root;
                            it.Param = param;
                            it.Title = Sfo.Get(param, "TITLE");
                            it.TitleId = Sfo.Get(param, "TITLE_ID");
                            it.ContentId = Sfo.Get(param, "CONTENT_ID");
                            it.Category = Sfo.Get(param, "CATEGORY");
                            it.AppVer = Sfo.Get(param, "APP_VER");
                            it.Kind = GameItem.KindOf(it.Category);

                            if (string.IsNullOrEmpty(it.TitleId))
                                throw new Exception("TITLE_ID is missing");

                            // appmeta/<TID>/param.sfo is overwritten by an installed patch and becomes
                            // CATEGORY=gp (APP_VER changes to the patch version and CONTENT_ID gets an
                            // HP9000 prefix), but the directory is still the base game, and nptitle /
                            // npbind still point to the original game's trophy set.
                            // Allow it as a patched base game; PkgBuilder changes CATEGORY back to gd
                            // in place, avoiding having the system treat the unlocker as an update package.
                            string cat = (it.Category ?? "").Trim();
                            if (it.Kind == GameKind.Update
                                && string.Equals(cat, "gp", StringComparison.OrdinalIgnoreCase))
                            {
                                it.Kind = GameKind.Game;
                                Log.Write("Allowing patched base game " + n + " (" + it.TitleId
                                    + ", CATEGORY=gp, APP_VER=" + it.AppVer + ")");
                            }
                            else if (it.Kind != GameKind.Game)
                            {
                                // DLC / gp / unrecognized category: still add to the list (marked red and not packageable),
                                // but log it instead of silently ignoring it.
                                Log.Write("Marking as not packageable " + n + " : CATEGORY="
                                    + (it.Category ?? "?") + "（" + it.KindText + "）");
                            }

                            lock (gate)
                            {
                                if (seen.Add(it.TitleId))
                                    list.Add(it);
                            }
                        }
                        catch (Exception ex)
                        {
                            lock (gate) { }
                            log("Skipping " + n + " : " + ex.Message);
                        }
                    });
            }

            watch.Stop();
            Log.Write("FTP scan complete: " + list.Count + " items in " + watch.ElapsedMilliseconds + " ms");
            log("Scan complete: " + list.Count + " items in " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0") + " seconds");
            return list;
        }

        /// <summary>Fetches nptitle / npbind / trophy before packaging.</summary>
        public static void EnsureFiles(GameItem it, Action<string> log)
        {
            string url = it.Origin.EndsWith("/") ? it.Origin : it.Origin + "/";

            // Game icon (used as the unlocker icon background). Download only during packaging,
            // not during scanning, to avoid an extra FTP request for each of hundreds of games.
            // Note: icon0.png is not in appmeta (which only contains npbind/nptitle), but under
            // user/appmeta/<TID>/ or external-drive user/appmeta/external/<TID>/.
            if (it.Icon0 == null || it.Icon0.Length == 0)
                it.Icon0 = DownloadIcon(it, url);

            if (it.FilesLoaded)
                return;

            it.Nptitle = Download(url + "nptitle.dat");
            it.Npbind = Download(url + "npbind.dat");

            Log.Write("Fetched files for " + it.TitleId + ": nptitle=" + (it.Nptitle == null ? "none" : it.Nptitle.Length + "B")
                + " npbind=" + (it.Npbind == null ? "none" : it.Npbind.Length + "B"));

            if (it.Npbind == null || it.Npbind.Length == 0)
                throw new Exception("npbind.dat is missing from remote " + url + " (the game may not have trophy data installed)");
            if (it.Nptitle == null || it.Nptitle.Length == 0)
                throw new Exception("nptitle.dat is missing from remote " + url);

            string npwr = FindNpwr(it.Npbind);
            if (npwr == null)
                npwr = FindNpwr(it.Nptitle);
            if (npwr == null)
                throw new Exception("Could not find NPWRxxxxx in npbind.dat");

            string root = it.RootUrl;
            if (string.IsNullOrEmpty(root))
                throw new Exception("FTP root path is missing (scan again)");

            // Trophies are under /user/trophy/conf/<NPWR>/TROPHY.TRP at the root, not under appmeta.
            string[] ids = new string[] { npwr, npwr + "_00" };
            foreach (string id in ids)
            {
                byte[] t = Download(root + "user/trophy/conf/" + id + "/TROPHY.TRP");
                if (t != null && t.Length > 0)
                {
                    it.Trophy = t;
                    Log.Write("Trophy file fetched from " + id + " (" + t.Length + "B)");
                    break;
                }
            }

            if (it.Trophy == null || it.Trophy.Length == 0)
                throw new Exception("Could not retrieve TROPHY.TRP; tried " + string.Join(" and ", ids)
                    + " (remote " + root + "user/trophy/conf/)");
            log("Fetched trophy file for " + it.TitleId + " (" + npwr + ")");
        }

        /// <summary>
        /// Finds the game cover according to PS4 storage locations:
        ///   Internal drive: /user/appmeta/&lt;TID&gt;/icon0.png
        ///   External drive: /mnt/ext0|ext1|usbN/user/appmeta/[external/]&lt;TID&gt;/icon0.png
        /// The appmeta directory itself has no icons, so try these locations first.
        /// If none are found (disc version, never launched, or base game deleted), return null
        /// so the template icon can be used as a fallback.
        /// </summary>
        private static byte[] DownloadIcon(GameItem it, string appmetaUrl)
        {
            string tid = it.TitleId;
            if (string.IsNullOrEmpty(tid))
                return null;

            List<string> cand = new List<string>();
            cand.Add(appmetaUrl + "icon0.png");

            string root = it.RootUrl;
            if (!string.IsNullOrEmpty(root))
            {
                string[] vols = new string[] { "", "mnt/ext0/", "mnt/ext1/", "mnt/usb0/", "mnt/usb1/" };
                foreach (string v in vols)
                {
                    cand.Add(root + v + "user/appmeta/" + tid + "/icon0.png");
                    cand.Add(root + v + "user/appmeta/external/" + tid + "/icon0.png");
                }
            }

            foreach (string u in cand)
            {
                // Try only once: most of these paths do not exist, so retries would waste time.
                byte[] b = Download(u, 1);
                if (b != null && b.Length > 512)
                {
                    Log.Write("Icon fetched from " + u + " (" + b.Length + "B)");
                    return b;
                }
            }

            Log.Write("icon0.png not found for " + tid + "; using template icon as fallback");
            return null;
        }

        private static string FindNpwr(byte[] data)
        {
            if (data == null)
                return null;

            for (int i = 0; i + 9 <= data.Length; i++)
            {
                if (data[i] != 'N' || data[i + 1] != 'P' || data[i + 2] != 'W' || data[i + 3] != 'R')
                    continue;

                bool ok = true;
                for (int j = 4; j < 9; j++)
                {
                    if (data[i + j] < '0' || data[i + j] > '9') { ok = false; break; }
                }
                if (!ok)
                    continue;

                return Encoding.ASCII.GetString(data, i, 9);
            }
            return null;
        }

        /// <summary>Downloads a file from the PS4; returns false on failure.</summary>
        public static bool TryDownload(string host, string remotePath, string localFile)
        {
            try
            {
                string url = "ftp://" + host + ":2121" + remotePath;
                byte[] d = Download(url);
                if (d == null || d.Length == 0)
                    return false;

                File.WriteAllBytes(localFile, d);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Download failed " + remotePath + " : " + ex.Message);
                return false;
            }
        }

        /// <summary>Uploads a local file to the PS4 (GoldHEN FTP STOR).</summary>
        public static bool Upload(string host, string remotePath, string localFile)
        {
            try
            {
                string url = "ftp://" + host + ":2121" + remotePath;
                byte[] data = File.ReadAllBytes(localFile);

                FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                req.Credentials = new NetworkCredential("anonymous", "anonymous@");
                req.Method = WebRequestMethods.Ftp.UploadFile;
                req.UsePassive = true;
                req.UseBinary = true;
                req.KeepAlive = false;
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;

                using (Stream s = req.GetRequestStream())
                    s.Write(data, 0, data.Length);
                using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                {
                    Log.Write("Uploaded " + remotePath + " (" + data.Length + "B): " + resp.StatusDescription.Trim());
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Upload failed " + remotePath + " : " + ex.Message);
                return false;
            }
        }

        private static List<string> ListDirs(string url)
        {
            List<string> names = new List<string>();

            FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
            req.Credentials = new NetworkCredential("anonymous", "anonymous@");
            req.Method = WebRequestMethods.Ftp.ListDirectoryDetails;
            req.UsePassive = true;
            req.UseBinary = true;
            req.KeepAlive = false;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;

            using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0)
                        continue;

                    bool isDir = line[0] == 'd' ||
                                 line.StartsWith("type=dir", StringComparison.OrdinalIgnoreCase);
                    if (!isDir)
                        continue;

                    string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0)
                        continue;

                    names.Add(parts[parts.Length - 1]);
                }
            }
            return names;
        }

        private static byte[] Download(string url)
        {
            return Download(url, 2);
        }

        /// <summary>
        /// attempts = 1 is used to probe locations that may not exist (e.g. icon paths),
        /// avoiding retries and sleeps for every 404 and saving several minutes during batch packaging.
        /// </summary>
        private static byte[] Download(string url, int attempts)
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                    req.Credentials = new NetworkCredential("anonymous", "anonymous@");
                    req.Method = WebRequestMethods.Ftp.DownloadFile;
                    req.UsePassive = true;
                    req.UseBinary = true;
                    req.KeepAlive = false;
                    req.Timeout = TimeoutMs;
                    req.ReadWriteTimeout = TimeoutMs;

                    using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                    using (Stream s = resp.GetResponseStream())
                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                            ms.Write(buf, 0, n);
                        return ms.ToArray();
                    }
                }
                catch
                {
                    if (attempt + 1 < attempts)
                        System.Threading.Thread.Sleep(150);
                }
            }
            return null;
        }
    }
}
