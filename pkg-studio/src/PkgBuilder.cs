using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace PkgStudio
{
    internal static class PkgBuilder
    {
        /// <summary>
        /// Uses the Unlocker shell from the template, adds the target game's four files, and
        /// packages them into a pkg. Returns the generated pkg path.
        /// 
        /// Note: eboot.bin must be the SCE ELF in the template directory (the output of
        /// create-fself -out). Installing a regular ELF or a fake SCE ELF with a manually
        /// changed e_type causes CE-30045-2 or CE-41839-5 ("Cannot start the application").
        /// </summary>
        public static string Build(GameItem it, string templateDir, string outDir, string workRoot,
                                   Action<string> log)
        {
            if (!it.Usable)
                throw new Exception("Type \"" + it.KindText + "\" cannot be used to create a trophy package");
            if (!it.FilesLoaded)
                throw new Exception("nptitle.dat or npbind.dat is missing");

            string zip = Path.Combine(templateDir, "CONTENTS.zip");
            if (!File.Exists(zip))
                throw new Exception("Template is missing: " + zip);

            string gp4Src = FindGp4(templateDir);
            if (gp4Src == null)
                throw new Exception("No .gp4 project file found in the template directory");

            string orbis = Orbis.EnsureTool(templateDir, workRoot);
            string tools = Path.GetDirectoryName(orbis);

            string work = Path.Combine(workRoot, "build_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(work);

            try
            {
                log("Extracting template...");
                string tpl = Path.Combine(work, "tpl");
                ZipFile.ExtractToDirectory(zip, tpl);

                string contents = PkgReader.FindDir(tpl, "CONTENTS");
                string target = Path.Combine(work, "CONTENTS");
                if (contents == null)
                {
                    // The zip root itself is CONTENTS.
                    Directory.Move(tpl, target);
                }
                else if (!string.Equals(contents, target, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Move(contents, target);
                }

                // 1. param.sfo: use the SFO included with the template (verified by Sony as packageable) as the base.
                //
                // The param.sfo in game appmeta is for the "currently installed version": patched
                // games have CATEGORY=gp / APP_VER=01.xx / TARGET_APP_VER / PUBTOOLINFO...
                // img_create validates against the gp4 app_type="full" and reports an error.
                //   "Format of the param file is not valid. (sce_sys/param.sfo,
                //    unexpected Application Version (APP_VER))"
                // The template SFO has only 20 fields, with APP_VER=01.00 / VERSION=01.00 /
                // CATEGORY=gd, so it is valid as-is. CONTENT_ID also uses the EP-prefixed base-game
                // format, avoiding the HP9000 patch prefix.
                // Only equal-length replacements and data-area writes are made; the SFO structure
                // is not rebuilt (a full rewrite previously caused CE-34629).
                string tplSfoPath = Path.Combine(target, "sce_sys", "param.sfo");
                if (!File.Exists(tplSfoPath))
                    throw new Exception("Template is missing sce_sys/param.sfo; cannot generate valid metadata");
                byte[] sfo = File.ReadAllBytes(tplSfoPath);

                string oldId = it.TitleId;
                if (string.IsNullOrEmpty(oldId) || oldId.Length != 9)
                    throw new Exception("Original TITLE_ID is not 9 characters: " + oldId);

                string newId = NewTitleId(oldId);
                string tplId = Sfo.Get(sfo, "TITLE_ID");
                if (string.IsNullOrEmpty(tplId) || tplId.Length != 9)
                    throw new Exception("Unexpected TITLE_ID in template param.sfo: " + tplId);

                Sfo.ReplaceInPlace(sfo, "TITLE_ID", tplId, newId);
                Sfo.ReplaceInPlace(sfo, "CONTENT_ID", tplId, newId);
                string newContentId = Sfo.Get(sfo, "CONTENT_ID");
                Log.Write("param.sfo uses template base: TITLE_ID " + oldId + " -> " + newId
                    + " / CONTENT_ID: " + newContentId);
                log("TITLE_ID: " + oldId + " -> " + newId);
                log("CONTENT_ID: " + newContentId);

                // Display name: get the original name from the game SFO and write it to the
                // template TITLE (max 128, which is sufficient). The template has only one TITLE
                // field, so write it with the "Trophy: " prefix.
                string gameTitle = null;
                try { gameTitle = Sfo.Get(it.Param, "TITLE"); } catch { }
                if (string.IsNullOrEmpty(gameTitle)) gameTitle = it.Title;
                Sfo.SetString(sfo, "TITLE", "Trophy: " + gameTitle);
                string displayName = Sfo.Get(sfo, "TITLE");
                Log.Write("Display name: " + displayName + " (template SFO base)");
                log("Display name: " + displayName);

                string sceSys = Path.Combine(target, "sce_sys");
                Directory.CreateDirectory(sceSys);
                File.WriteAllBytes(Path.Combine(sceSys, "param.sfo"), sfo);

                // 2. nptitle.dat: NP Title ID must match TITLE_ID in param.sfo,
                //    otherwise img_create rejects packaging:
                //    "Format of the NP Title file is not valid. (nptitle.dat, NP Title ID mismatch)"
                //    Therefore, update it here to the new ID ("TITLEID_00" → "XDPXxxxxx_00").
                byte[] npt = Sfo.ReplaceBytes(it.Nptitle,
                    Encoding.UTF8.GetBytes(oldId + "_00"),
                    Encoding.UTF8.GetBytes(newId + "_00"));
                File.WriteAllBytes(Path.Combine(sceSys, "nptitle.dat"), npt);
                File.WriteAllBytes(Path.Combine(sceSys, "npbind.dat"), it.Npbind);

                // 3. trophy00.trp: whether to include it depends on the number of DLC trophy groups.
                //    Group count = number of GRxxx.PNG icons in the TRP entry table (verified against
                //    five real console games and matching the trophy database group_num exactly;
                //    note that the number of TROP_XX.ESFM files is not the group count).
                //
                //    Single-group games (GR=0, no DLC trophies): include the TRP; this has been
                //    extensively verified as working.
                //    Multi-group games (GR>0, with DLC trophies, e.g. Tales of Zestiria GR=1 or
                //    DRIVECLUB GR=21): automatically omit the TRP. Trophy definitions on the
                //    console, updated by the game/DLC, are authoritative; the unlocker can register
                //    with existing trophy sets using NPCOMMID from npbind.
                //      Prerequisite: the game must have been launched on this console and its trophy
                //      sets created; otherwise registration fails. Launch the game once before
                //      installing the unlocker package.
                //      Background: including a TRP for a multi-group game has caused failures
                //      (the Tales of Zestiria incident). If trophy-set registration fails midway,
                //      it leaves an "empty record" in the console's trophy_local.db (the title row
                //      exists but all detail rows are empty), causing NP-32339-0 for all trophy
                //      operations on the console, with no automatic recovery.
                //
                //    Manual switches (place an empty file in template):
                //      no-trophy-trp     Never package a TRP.
                //      force-trophy-trp  Force TRP packaging (for comparison testing; dangerous).
                int grps = CountTrophyGroupIcons(it.Trophy);
                int npCommIds = CountNpCommIds(it.Npbind);
                bool markerNoTrp = File.Exists(Path.Combine(templateDir, "no-trophy-trp"));
                bool markerForceTrp = File.Exists(Path.Combine(templateDir, "force-trophy-trp"));
                bool skipTrp;
                if (it.Trophy == null)
                {
                    // No trophyNN.trp exists in the package (e.g. PROTOTYPE BIOHAZARD only has
                    // 01/02, or the package has no TRP). With no TRP to write, use no-trophy-trp
                    // and register trophy sets from existing definitions in /user/trophy/conf/.
                    skipTrp = true;
                    log("No trophyNN.trp in package → omitting trophy00.trp; using existing console definitions");
                    Log.Write("No trophyNN.trp in package; automatically using no-trophy-trp (game must have been launched on this console once)");
                }
                else if (markerNoTrp)
                {
                    skipTrp = true;
                    log("no-trophy-trp marker: omitting trophy00.trp");
                    Log.Write("no-trophy-trp: manual marker active; omitting TRP");
                }
                else if (npCommIds > 1 && !markerForceTrp)
                {
                    // Collection games have multiple NPCOMMIDs in npbind but only one TROPHY.TRP
                    // on the console (FtpSource gets it from the first commid). A package TRP
                    // covers only the first trophy set, leaving the other commids undefined and
                    // causing system startup/trophy loading problems. Testing showed that for
                    // CUSA06133 (Naruto trilogy), the app never reached main after packaging this way.
                    // Match the verified working CUSA01399: omit the TRP and use the existing
                    // definitions on the console in /user/trophy/conf/ (one for each commid).
                    skipTrp = true;
                    log("npbind has " + npCommIds + " NPCOMMIDs (collection) → automatically omitting trophy00.trp");
                    log("Package TRP covers only the first trophy set; others use existing console definitions. Press □ to switch sets.");
                    Log.Write("Multiple commids: npbind=" + npCommIds + "; automatically using no-trophy-trp"
                        + " (same as CUSA01399, avoids startup failures caused by a TRP covering only the first commid)");
                }
                else if (grps > 0 && !markerForceTrp)
                {
                    skipTrp = true;
                    log("Detected " + grps + " DLC trophy groups (multiple trophy sets) → automatically omitting trophy00.trp");
                    log("The unlocker will register with existing trophy sets on the console (the game must have been launched on this console once)");
                    Log.Write("Multi-group protection: TRP contains " + grps + " DLC trophy groups (GRxxx.PNG); automatically using no-trophy-trp. "
                        + "Including a TRP for a multi-group game may create an empty trophy database record (NP-32339-0 global error; Tales of Zestiria incident). "
                        + "To force packaging, place the force-trophy-trp marker in template.");
                }
                else
                {
                    skipTrp = false;
                    if (markerForceTrp && grps > 0)
                    {
                        log("Warning: force-trophy-trp forces TRP packaging (" + grps + " DLC groups; risky)");
                        Log.Write("Warning: force-trophy-trp marker active; forcing packaging of multi-group TRP (" + grps + " groups)");
                    }
                    else if (grps < 0)
                    {
                        log("Could not parse TRP structure; packaging trophy00.trp unchanged");
                        Log.Write("TRP parsing failed (invalid magic or entry table); packaging unchanged");
                    }
                    else
                    {
                        log("Single trophy set (no DLC groups); packaging trophy00.trp normally");
                        Log.Write("TRP group count=0 (single group); packaging TRP normally");
                    }
                    string trophyDir = Path.Combine(sceSys, "trophy");
                    Directory.CreateDirectory(trophyDir);
                    File.WriteAllBytes(Path.Combine(trophyDir, "trophy00.trp"), it.Trophy);
                }

                // 4.5 eboot: use the custom UI version by default (unlocker-app, placed in
                // template/eboot.bin by CI). Build 796d596 was verified to work for games without
                // DLC trophies. It was once suspected of causing NP errors, so the legacy tool
                // eboot was restored by default; testing disproved this: games with DLC trophies
                // produced the same error with the legacy eboot, and the distinguishing factor was
                // the DLC trophy groups. For comparison testing, place an empty use-legacy-eboot
                // marker in template to use the official 8.6 MB np_trophy sample eboot from CONTENTS.zip.
                string ebootCustom = Path.Combine(templateDir, "eboot.bin");
                bool useLegacy = File.Exists(Path.Combine(templateDir, "use-legacy-eboot"));
                bool useCustom = !useLegacy && File.Exists(ebootCustom);

                if (useCustom)
                {
                    // Accept only SCE ELF output from create-fself (e_type=0xFE10).
                    // A regular ELF / SELF causes CE-30045-2 when installed, so report it here instead.
                    byte[] eh = File.ReadAllBytes(ebootCustom);
                    if (eh.Length < 20 || eh[0] != 0x7F || eh[1] != (byte)'E' ||
                        eh[2] != (byte)'L' || eh[3] != (byte)'F' ||
                        (eh[16] | (eh[17] << 8)) != 0xFE10)
                    {
                        log("Warning: eboot.bin is not SCE ELF; the generated package may not start");
                        Log.Write("Warning: template/eboot.bin is not SCE ELF (e_type should be 0xFE10)");
                    }

                    string hash;
                    using (var sha = System.Security.Cryptography.SHA1.Create())
                        hash = BitConverter.ToString(sha.ComputeHash(eh)).Replace("-", "").Substring(0, 8);

                    File.Copy(ebootCustom, Path.Combine(target, "eboot.bin"), true);
                    log("Replaced eboot.bin (custom UI version, " + eh.Length + " byte SCE ELF, sha1 " + hash + ")");
                    Log.Write("Using custom eboot: " + ebootCustom + " (" + eh.Length + " bytes, sha1 " + hash + ")");
                }
                else
                {
                    string ebootLegacy = Path.Combine(target, "eboot.bin");
                    byte[] eh = File.Exists(ebootLegacy) ? File.ReadAllBytes(ebootLegacy) : new byte[0];
                    bool sce = eh.Length >= 20 && eh[0] == 0x7F && eh[1] == (byte)'E'
                               && eh[2] == (byte)'L' && eh[3] == (byte)'F'
                               && (eh[16] | (eh[17] << 8)) == 0xFE10;
                    string hash;
                    using (var sha = System.Security.Cryptography.SHA1.Create())
                        hash = BitConverter.ToString(sha.ComputeHash(eh)).Replace("-", "").Substring(0, 8);

                    log("[Comparison] Using legacy tool eboot from template (" + eh.Length + " bytes"
                        + (sce ? " SCE ELF" : ", invalid format") + ", sha1 " + hash + ")");
                    Log.Write("eboot: keeping the legacy tool's official np_trophy sample from CONTENTS.zip, "
                        + eh.Length + " bytes, sha1 " + hash + ", SCE=" + sce);
                    if (!sce)
                        throw new Exception("The eboot.bin included with the template is not SCE ELF; cannot package");
                }

                // 4.6 Unlock order file: only the custom UI reads /app0/trophy_order.csv; the legacy eboot does not.
                string orderLocal = Path.Combine(outDir, "trophy_order_" + it.TitleId + ".csv");
                bool hasOrder = useCustom && File.Exists(orderLocal);
                if (hasOrder)
                {
                    File.Copy(orderLocal, Path.Combine(target, "trophy_order.csv"), true);
                    log("Added unlock order file (delay unit: seconds)");
                    Log.Write("Unlock order file: " + orderLocal);
                }

                // 4.7 UI font (only the custom UI uses FreeType to render text, reading /app0/font.ttf).
                string fontCustom = Path.Combine(templateDir, "font.ttf");
                bool hasFont = useCustom && File.Exists(fontCustom);
                if (hasFont)
                {
                    File.Copy(fontCustom, Path.Combine(target, "font.ttf"), true);
                    Log.Write("UI font: " + fontCustom);
                }
                else if (useCustom)
                {
                    Log.Write("Warning: font.ttf is missing from template; the unlocker UI will exit because it has no font");
                    log("Warning: font.ttf is missing from template and the UI cannot start; use the latest tool directory");
                }

                // 4.7b Trophy-set manifest (essential for collection games).
                // npbind.dat is a protected system file: gp4 places it in sce_sys/, which the
                // system trophy service can read, but a big app cannot open
                // open("/app0/sce_sys/npbind.dat") at runtime.
                // Therefore, parse the label + NPCOMMID into plain text during packaging and place
                // it in the /app0 root; the unlocker reads /app0/games.csv (which, like font.ttf
                // and trophy_order.csv, is accessible).
                bool hasGames = useCustom;
                if (hasGames)
                {
                    int n = WriteGamesCsv(it.Npbind, Path.Combine(target, "games.csv"));
                    Log.Write("Trophy-set manifest: " + n + " entries (games.csv)");
                    log("Trophy-set manifest: " + n + " entries");
                }

                // 4.8 Icon: use the game's own icon0.png as the background, with a trophy icon overlaid in the center.
                //     gp4 already has a sce_sys/icon0.png entry, so replace the file directly.
                string overlayPath = Path.Combine(templateDir, "icon1.png");
                byte[] overlay = File.Exists(overlayPath) ? File.ReadAllBytes(overlayPath) : null;
                string iconDst = Path.Combine(sceSys, "icon0.png");
                byte[] composed = IconBuilder.Compose(it.Icon0, overlay, iconDst);
                if (composed != null)
                {
                    File.WriteAllBytes(iconDst, composed);
                    log("Icon: game cover + trophy (512×512)");
                    Log.Write("Composed icon0.png (" + composed.Length + "B, background: "
                        + (it.Icon0 != null && it.Icon0.Length > 0 ? "game icon" : "template icon") + ")");
                }
                else if (overlay == null)
                {
                    log("Warning: icon1.png is missing from template; keeping template icon unchanged");
                    Log.Write("Warning: icon1.png is missing from template; icon was not composed");
                }
                else
                {
                    log("Warning: no usable background; keeping template icon unchanged");
                }

                // 4. gp4: change content_id only.
                string xml = File.ReadAllText(gp4Src, Encoding.UTF8);
                xml = ReplaceContentId(xml, newContentId);

                // 4.9 When omitting the TRP, also remove its file entry from gp4;
                //     otherwise img_create reports an error because the orig file is missing.
                if (skipTrp)
                {
                    const string trpLine = "<file targ_path=\"sce_sys/trophy/trophy00.trp\"";
                    int p = xml.IndexOf(trpLine, StringComparison.OrdinalIgnoreCase);
                    if (p < 0)
                        throw new Exception("trophy00.trp will not be packaged, but its file entry was not found in gp4; cannot continue");
                    int e = xml.IndexOf('>', p);
                    if (e < 0)
                        throw new Exception("Invalid trophy00.trp entry format in gp4");
                    xml = xml.Remove(p, e - p + 1);
                    log("Removed trophy00.trp entry from gp4");
                    Log.Write("no-trophy-trp: removed sce_sys/trophy/trophy00.trp from gp4");
                }

                if ((hasOrder || hasFont || hasGames) && xml.IndexOf("</files>", StringComparison.Ordinal) > 0)
                {
                    StringBuilder extra = new StringBuilder();

                    if (hasOrder)
                        extra.Append("    <file targ_path=\"trophy_order.csv\" orig_path=\"CONTENTS\\trophy_order.csv\" />\r\n");
                    if (hasFont)
                        extra.Append("    <file targ_path=\"font.ttf\" orig_path=\"CONTENTS\\font.ttf\" />\r\n");
                    if (hasGames)
                        extra.Append("    <file targ_path=\"games.csv\" orig_path=\"CONTENTS\\games.csv\" />\r\n");

                    xml = xml.Replace("</files>", extra.ToString() + "  </files>");
                }

                string gp4 = Path.Combine(work, "project.gp4");
                File.WriteAllText(gp4, xml, new UTF8Encoding(false));

                // 5. Package.
                if (!Directory.Exists(outDir))
                    Directory.CreateDirectory(outDir);

                log("Packaging...");
                HashSet<string> before = new HashSet<string>(
                    Directory.GetFiles(outDir, "*.pkg"), StringComparer.OrdinalIgnoreCase);

                string output = Orbis.Run(orbis,
                    "img_create --oformat pkg \"" + gp4 + "\" \"" + outDir + "\"", tools);
                Log.Write("img_create output: " + (string.IsNullOrEmpty(output) ? "(empty)" : Trim(output)));

                if (output.IndexOf("[Error]", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new Exception("img_create reported an error; the artifact is unusable.\r\n\r\norbis-pub-cmd output:\r\n" + Trim(output));

                string made = null;
                foreach (string f in Directory.GetFiles(outDir, "*.pkg"))
                {
                    if (!before.Contains(f)) { made = f; break; }
                }
                if (made == null)
                    throw new Exception("img_create did not produce a pkg (no new file in the output directory).\r\n\r\norbis-pub-cmd output:\r\n" + Trim(output));

                // 6. Rename to a readable ASCII filename.
                string nice = Path.Combine(outDir, SafeName(it.Title) + "_" + newId + ".pkg");
                try
                {
                    if (File.Exists(nice)) File.Delete(nice);
                    File.Move(made, nice);
                    made = nice;
                }
                catch { }

                return made;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        private static string ReplaceContentId(string xml, string newContentId)
        {
            const string marker = "content_id=\"";
            int i = xml.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                throw new Exception("content_id not found in gp4");

            int start = i + marker.Length;
            int end = xml.IndexOf('"', start);
            if (end < 0)
                throw new Exception("Invalid content_id format in gp4");

            return xml.Substring(0, start) + newContentId + xml.Substring(end);
        }

        /// <summary>
        /// Writes the service label + NPCOMMID from npbind.dat to games.csv in the app0 root,
        /// where it can be read by the application.
        ///
        /// npbind = 132B header + N*384B blocks + 16B trailer; the big-endian block count is at
        /// header offset 0x1C. Block +0 = "NPWRxxxxx_00" (12B); +16 = ASCII-digit NP Service Label.
        /// Single-set games use '0'; the Uncharted collection uses '1'/'2'/'3' (no 0).
        /// CSV format per line: label,label_ascii,npcommid; lines beginning with '#' are comments.
        /// If no blocks can be parsed, writes "0,48,single" as a fallback to preserve legacy behavior.
        /// </summary>
        private static int WriteGamesCsv(byte[] d, string path)
        {
            var lines = new List<string>();
            lines.Add("# label,label_ascii,npcommid");
            int n = 0;

            if (d != null && d.Length >= 148)
            {
                int blocks = (d[28] << 24) | (d[29] << 16) | (d[30] << 8) | d[31];
                if (blocks < 1 || blocks > 8) blocks = 1;

                for (int i = 0; i < blocks; i++)
                {
                    int off = 132 + i * 384;
                    if (off + 17 > d.Length) break;
                    if (d[off] != (byte)'N' || d[off + 1] != (byte)'P'
                        || d[off + 2] != (byte)'W' || d[off + 3] != (byte)'R')
                        continue;

                    byte c = d[off + 16];
                    int label = (c >= (byte)'0' && c <= (byte)'9') ? c - (byte)'0' : i;
                    string commid = Encoding.ASCII.GetString(d, off, 12).TrimEnd('\0');
                    lines.Add(label + "," + (int)c + "," + commid);
                    n++;
                }
            }

            if (n == 0)
            {
                lines.Add("0,48,single");
                n = 1;
            }

            File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            return n;
        }

        /// <summary>
        /// Counts NPCOMMID blocks in npbind.dat (greater than 1 for collection games).
        /// Uses the same parsing as WriteGamesCsv: 132B header + N*384B blocks; big-endian
        /// block count at header offset 0x1C.
        /// Used to avoid packaging only the first commid's TRP when there are multiple commids
        /// (see the skipTrp check).
        /// </summary>
        private static int CountNpCommIds(byte[] d)
        {
            if (d == null || d.Length < 148)
                return 0;

            int blocks = (d[28] << 24) | (d[29] << 16) | (d[30] << 8) | d[31];
            if (blocks < 1 || blocks > 8)
                blocks = 1;

            int n = 0;
            for (int i = 0; i < blocks; i++)
            {
                int off = 132 + i * 384;
                if (off + 17 > d.Length) break;
                if (d[off] == (byte)'N' && d[off + 1] == (byte)'P'
                    && d[off + 2] == (byte)'W' && d[off + 3] == (byte)'R')
                    n++;
            }
            return n;
        }

        /// <summary>
        /// Counts DLC trophy-group icons (GRxxx.PNG) in the TRP; this equals the number of DLC trophy groups.
        ///
        /// TRP entry-table structure was verified using conf files from five real console games:
        /// header magic is DCA24D00 (on-disk bytes dc a2 4d 00), the entry table starts at 0x60,
        /// entries are 0x40 bytes each, and the first 32 bytes contain a null-terminated filename.
        /// Testing showed the number of group icons exactly matches group_num in the console's
        /// trophy_local.db:
        ///   Tales of Zestiria 1 (Alisha's After Episode) / NPWR06616 0 / NPWR09367 1 /
        ///   DRIVECLUB 21 / DJMAX RESPECT 14
        /// Note: the number of TROP_XX.ESFM files is not the number of groups (single-group games
        /// often have a dozen ESFM files), so it cannot be used to determine the count.
        /// Returns -1 on parsing failure (invalid magic / unreadable entry table); the caller
        /// falls back to packaging the TRP unchanged.
        /// </summary>
        private static int CountTrophyGroupIcons(byte[] trp)
        {
            if (trp == null || trp.Length < 0xA0)
                return -1;
            if (trp[0] != 0xDC || trp[1] != 0xA2 || trp[2] != 0x4D || trp[3] != 0x00)
                return -1;

            int count = 0;
            for (int off = 0x60; off + 0x40 <= trp.Length; off += 0x40)
            {
                int len = 0;
                while (len < 32 && trp[off + len] != 0) len++;
                if (len == 0) break;                        // Empty name = end of the entry table.
                bool printable = true;
                for (int i = 0; i < len; i++)
                {
                    byte c = trp[off + i];
                    if (c < 0x21 || c > 0x7E) { printable = false; break; }
                }
                if (!printable) break;                      // Reached the data region.

                // GR + at least one digit + .PNG
                if (len > 6 && trp[off] == (byte)'G' && trp[off + 1] == (byte)'R'
                    && trp[off + len - 4] == (byte)'.' && trp[off + len - 3] == (byte)'P'
                    && trp[off + len - 2] == (byte)'N' && trp[off + len - 1] == (byte)'G')
                {
                    bool digits = true;
                    for (int i = 2; i < len - 4; i++)
                    {
                        byte c = trp[off + i];
                        if (c < '0' || c > '9') { digits = false; break; }
                    }
                    if (digits) count++;
                }
            }
            return count;
        }

        private static string FindGp4(string dir)
        {
            if (!Directory.Exists(dir))
                return null;
            string[] hits = Directory.GetFiles(dir, "*.gp4", SearchOption.TopDirectoryOnly);
            return hits.Length > 0 ? hits[0] : null;
        }

        private static string NewestPkg(string dir)
        {
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string f in Directory.GetFiles(dir, "*.pkg"))
            {
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime) { bestTime = t; best = f; }
            }
            return best;
        }

        /// <summary>
        /// Converts the game title to a valid Windows filename while **preserving non-English characters**.
        /// Previously, only A-Z0-9, spaces, hyphens, and underscores were retained, stripping
        /// non-English titles and leaving only the Title ID in the package name.
        /// Now only the nine characters forbidden by Windows are replaced with their full-width
        /// equivalents (e.g. Uncharted: xxx → Uncharted：xxx), preserving information while
        /// keeping the filename valid.
        /// </summary>
        public static string SafeName(string title)
        {
            if (string.IsNullOrEmpty(title))
                return "Unlocker";

            StringBuilder sb = new StringBuilder(title.Length);
            foreach (char c in title)
            {
                switch (c)
                {
                    case '\\': sb.Append('＼'); continue;
                    case '/': sb.Append('／'); continue;
                    case ':': sb.Append('：'); continue;
                    case '*': sb.Append('＊'); continue;
                    case '?': sb.Append('？'); continue;
                    case '"': sb.Append('＂'); continue;
                    case '<': sb.Append('＜'); continue;
                    case '>': sb.Append('＞'); continue;
                    case '|': sb.Append('｜'); continue;
                }

                if (char.IsControl(c))
                    continue;
                sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }

            string s = sb.ToString();
            while (s.Contains("  "))
                s = s.Replace("  ", " ");
            s = s.Trim().TrimEnd('.', ' ');

            // Leave room for "title_ID.pkg" to keep the total path below MAX_PATH.
            if (s.Length > 80)
                s = s.Substring(0, 80).TrimEnd('.', ' ', '　');

            return s.Length == 0 ? "Unlocker" : s;
        }

        /// <summary>Derives a unique XDPX##### from the original Title ID, matching the legacy tool.</summary>
        public static string NewTitleId(string gameTitleId)
        {
            uint h = 2166136261u;
            foreach (char c in gameTitleId.ToUpperInvariant())
            {
                h ^= c;
                h *= 16777619u;
            }
            return "XDPX" + (h % 100000u).ToString("D5");
        }

        private static string Trim(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(no output)";
            return s.Length > 1500 ? s.Substring(0, 1500) : s;
        }
    }
}

