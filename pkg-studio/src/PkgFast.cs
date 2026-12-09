using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace PkgStudio
{
    /// <summary>
    /// Reads pkg files directly using the PS4_Tools library — exactly as the original TrophyUnlocker does.
    ///
    /// Key point: the object returned by Read_PKG already contains **all entry data**
    /// (pkg.Entires[i].file_data). The original iterates over entries and gets the required
    /// files by CustomName without extracting or calling orbis-pub-cmd.
    /// This was initially mistaken for a metadata-only reader, leading to unnecessary extraction;
    /// this restores the original approach.
    /// </summary>
    internal static class PkgFast
    {
        // Entry-name constants, identical to the original Form1.btnPKG_Click (note the two underscores in TROPHY).
        private const string NAME_PARAM = "PARAM_SFO";
        private const string NAME_NPTITLE = "NPTITLE_DAT";
        private const string NAME_NPBIND = "NPBIND_DAT";
        private const string NAME_ICON0 = "ICON0_PNG";

        // The trophy entry is not always trophy00: testing found that PROTOTYPE BIOHAZARD
        // (CUSA06545) contains only TROPHY__TROPHY01_TRP / TROPHY__TROPHY02_TRP; the Devil May Cry
        // collection and Uncharted Legacy also have several. Hard-coding 00 leaves trophy null,
        // marks these packages incomplete, and falls back to Orbis (which often cannot open them).
        // Match any number and collect all entries (for collections); use the lowest-numbered TRP as the main one.
        private static readonly Regex ReTrophy = new Regex(@"^TROPHY__TROPHY(\d+)_TRP$", RegexOptions.IgnoreCase);

        public static bool Fill(GameItem it)
        {
            // Try on-demand reading first: for packages of tens of GB, parse only the entry table
            // and read a few small entries, avoiding OOM from huge entries and 32-bit offset issues.
            if (PkgNeeded.Fill(it))
                return true;

            // Unsupported encryption types / malformed packages fall back to the original full read.
            try
            {
                PS4_Tools.PKG.SceneRelated.Unprotected_PKG pkg =
                    PS4_Tools.PKG.SceneRelated.Read_PKG(it.Origin);

                if (pkg == null)
                    return false;

                // ---- 1. Get the required files directly from the entry table; do not extract. ----
                List<KeyValuePair<int, byte[]>> trophies = new List<KeyValuePair<int, byte[]>>();
                if (pkg.Entires != null)
                {
                    for (int i = 0; i < pkg.Entires.Length; i++)
                    {
                        var entry = pkg.Entires[i];
                        if (entry.file_data == null)
                            continue;

                        string name = entry.CustomName ?? "";
                        switch (name)
                        {
                            case NAME_PARAM: it.Param = entry.file_data; break;
                            case NAME_NPTITLE: it.Nptitle = entry.file_data; break;
                            case NAME_NPBIND: it.Npbind = entry.file_data; break;
                            case NAME_ICON0: it.Icon0 = entry.file_data; break;
                            default:
                                Match m = ReTrophy.Match(name);
                                if (m.Success)
                                {
                                    int num;
                                    if (!int.TryParse(m.Groups[1].Value, out num)) num = int.MaxValue;
                                    trophies.Add(new KeyValuePair<int, byte[]>(num, entry.file_data));
                                }
                                break;
                        }
                    }
                }

                // Use the lowest-numbered TRP as the main one; retain all for the packager as needed.
                if (trophies.Count > 0)
                {
                    trophies.Sort(delegate (KeyValuePair<int, byte[]> a, KeyValuePair<int, byte[]> b)
                    {
                        return a.Key.CompareTo(b.Key);
                    });
                    it.Trophies = new List<byte[]>();
                    foreach (KeyValuePair<int, byte[]> kv in trophies)
                        it.Trophies.Add(kv.Value);
                    it.Trophy = trophies[0].Value;
                }

                // ---- 2. Metadata: parse param.sfo bytes with our own parser; do not depend on the library's internals. ----
                if (it.Param != null)
                {
                    string title = Sfo.Get(it.Param, "TITLE");
                    string tid = Sfo.Get(it.Param, "TITLE_ID");
                    string cat = Sfo.Get(it.Param, "CATEGORY");
                    string ver = Sfo.Get(it.Param, "APP_VER");

                    if (!string.IsNullOrEmpty(title)) it.Title = title;
                    if (!string.IsNullOrEmpty(tid)) it.TitleId = tid;
                    if (!string.IsNullOrEmpty(cat)) it.Category = cat;
                    if (!string.IsNullOrEmpty(ver)) it.AppVer = ver;
                }

                // Fallback: title / Content ID provided by the library.
                if (string.IsNullOrEmpty(it.Title) && !string.IsNullOrEmpty(pkg.PS4_Title))
                    it.Title = pkg.PS4_Title;
                if (string.IsNullOrEmpty(it.ContentId) && !string.IsNullOrEmpty(pkg.Content_ID))
                    it.ContentId = pkg.Content_ID;

                it.Kind = GameItem.KindOf(it.Category);

                Log.Write("Direct pkg read: " + it.Title + " / " + it.TitleId + " / " + it.Category
                    + " | param=" + Size(it.Param)
                    + " nptitle=" + Size(it.Nptitle)
                    + " npbind=" + Size(it.Npbind)
                    + " trophy=" + Size(it.Trophy)
                    + " (" + (it.Trophies == null ? 0 : it.Trophies.Count) + " TRPs total)");

                return true;
            }
            catch (Exception ex)
            {
                Log.Write("PS4_Tools read failed (" + it.Origin + "): " + ex.Message);
                return false;
            }
        }

        private static string Size(byte[] b)
        {
            return b == null ? "none" : (b.Length / 1024) + "KB";
        }
    }
}
