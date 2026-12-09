# Patch PS4_Tools TrophyUnlocker to assign a unique Title ID to each game.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File apply-patch.ps1 -RepoPath D:\PS4_Tools
#
# Performs three operations (safe to rerun; already-applied changes are skipped):
#   1. Copy TitleIdUtil.cs into the TrophyUnlocker directory and add it to the csproj.
#   2. Form1.cs: calculate newpkgid at runtime.
#   3. Back up the original file as .bak.

param(
    [Parameter(Mandatory = $true)][string]$RepoPath,

    # Optional: path to bin\Release (contains prebuilt PS4_Tools.dll / PARAM.SFO.dll).
    # When provided, also fixes the broken ProjectReference and HintPath containing the
    # author's local absolute path, allowing builds without the PS4_Tools project source.
    [string]$ReferenceDir
)

$ErrorActionPreference = 'Stop'

function Write-Step($msg) { Write-Host "[*] $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "[+] $msg" -ForegroundColor Green }
function Write-Warn2($msg){ Write-Host "[!] $msg" -ForegroundColor Yellow }

# Replaces an entire C# method by matching braces, avoiding regex over nested braces in the method body.
function Replace-CSharpMethod {
    param([string]$Source, [string]$Signature, [string]$NewText)

    $idx = $Source.IndexOf($Signature)
    if ($idx -lt 0) { throw "Method not found: $Signature" }

    $braceStart = $Source.IndexOf('{', $idx)
    if ($braceStart -lt 0) { throw "Method body missing: $Signature" }

    $depth = 0
    $end = -1
    for ($i = $braceStart; $i -lt $Source.Length; $i++) {
        $ch = $Source[$i]
        if ($ch -eq '{') { $depth++ }
        elseif ($ch -eq '}') {
            $depth--
            if ($depth -eq 0) { $end = $i; break }
        }
    }
    if ($end -lt 0) { throw "Method braces do not match: $Signature" }

    # Replace from the indentation at the start of the method's line to avoid leaving a blank line.
    $lineStart = $Source.LastIndexOf("`n", $idx) + 1

    return $Source.Substring(0, $lineStart) + $NewText + $Source.Substring($end + 1)
}

# Inserts code after a specified method (for helper methods, regardless of the existing method body).
function Insert-AfterCSharpMethod {
    param([string]$Source, [string]$Signature, [string]$Text)

    $idx = $Source.IndexOf($Signature)
    if ($idx -lt 0) { throw "Method not found: $Signature" }

    $braceStart = $Source.IndexOf('{', $idx)
    if ($braceStart -lt 0) { throw "Method body missing: $Signature" }

    $depth = 0
    $end = -1
    for ($i = $braceStart; $i -lt $Source.Length; $i++) {
        $ch = $Source[$i]
        if ($ch -eq '{') { $depth++ }
        elseif ($ch -eq '}') {
            $depth--
            if ($depth -eq 0) { $end = $i; break }
        }
    }
    if ($end -lt 0) { throw "Method braces do not match: $Signature" }

    return $Source.Insert($end + 1, "`r`n" + $Text)
}

$projDir = Join-Path $RepoPath 'TrophyUnlocker'
$form    = Join-Path $projDir 'Form1.cs'
$csproj  = Join-Path $projDir 'TrophyUnlocker.csproj'
$utilSrc = Join-Path $PSScriptRoot 'TitleIdUtil.cs'
$utilDst = Join-Path $projDir 'TitleIdUtil.cs'

if (-not (Test-Path $form))   { throw "Not found: $form; -RepoPath must point to the PS4_Tools repository root" }
if (-not (Test-Path $utilSrc)){ throw "Not found: $utilSrc; place TitleIdUtil.cs and this script in the same directory" }

# ---------- 1. Copy utility classes ----------
Write-Step 'Installing utility classes'
$utilFiles = @('TitleIdUtil.cs', 'SfoUtil.cs', 'GameFile.cs')
foreach ($name in $utilFiles) {
    $s = Join-Path $PSScriptRoot $name
    if (-not (Test-Path $s)) { throw "Not found: $s; place the patch .cs files and this script in the same directory" }
    Copy-Item $s (Join-Path $projDir $name) -Force
    Write-Ok "Copied $name"
}

# ---------- 2. Add to csproj ----------
if (Test-Path $csproj) {
    $xml = Get-Content $csproj -Raw -Encoding UTF8
    $add = @()
    foreach ($name in $utilFiles) {
        if ($xml -notmatch [regex]::Escape($name)) { $add += $name }
    }
    if ($add.Count -gt 0) {
        # Older csproj files use explicit Compile items; add a separate ItemGroup before </Project>.
        # Do not regex-match the existing <Compile Include="Form1.cs">: in the real project it has
        # a <SubType> child and is <Compile ...>...</Compile>, not self-closing, so line matching fails.
        if ($xml -match '</Project>') {
            $items = ($add | ForEach-Object { "    <Compile Include=`"$_`" />" }) -join "`r`n"
            $inject = "  <ItemGroup>`r`n$items`r`n  </ItemGroup>`r`n</Project>"
            $xml = $xml -replace '</Project>', $inject
            [System.IO.File]::WriteAllText($csproj, $xml, [System.Text.Encoding]::UTF8)
            Write-Ok ("Added to csproj: " + ($add -join ', '))
        } else {
            Write-Warn2 'Could not find </Project> in csproj; add the .cs files to the project manually'
        }
    } else {
        Write-Ok 'Utility classes already listed in csproj; skipping'
    }
} else {
    Write-Warn2 "Could not find $csproj; ignore this if it is an SDK-style project (.cs files are included automatically)"
}

# ---------- 3. Update Form1.cs ----------
Write-Step 'Updating Form1.cs'

$src = [System.IO.File]::ReadAllText($form, [System.Text.Encoding]::UTF8)

$needTitlePatch = ($src -notmatch 'TitleIdUtil\.ForGameNpTitle')
$needNamePatch  = ($src -notmatch 'char\.IsLetterOrDigit')

# --- 3.1 Unique Title ID ---
if ($needTitlePatch) {

    # Declare newpkgid first and assign it later (sfo is created afterwards and cannot be referenced yet).
    $before = $src
    $src = $src -replace 'string\s+newpkgid\s*=\s*"XDPX30000_00"\s*;',
                         'string newpkgid;   // Patch: calculate from the game Title ID below'

    if ($src -eq $before) {
        throw 'Could not match string newpkgid = "XDPX30000_00"; source version may differ; verify manually'
    }

    # Assign immediately after creating sfo.
    $before = $src
    $src = $src -replace '(var\s+sfo\s*=\s*new\s+Param_SFO\.PARAM_SFO\([^;]*\)\s*;)',
                         "`$1`r`n            newpkgid = TitleIdUtil.ForGameNpTitle(sfo.TitleID);   // Patch: unique Title ID"

    if ($src -eq $before) {
        throw 'Could not match var sfo = new Param_SFO.PARAM_SFO(...); source version may differ; verify manually'
    }
    Write-Ok 'Title ID is now calculated per game'
} else {
    Write-Ok 'Title ID patch already present; skipping'
}

# --- 3.2 Filename sanitization: preserve non-English characters ---
# The original allowed only 0-9A-Za-z, ., _, and spaces, stripping CJK titles entirely.
# File.Move then targeted "\.pkg"; the exception was silently swallowed by the background thread,
# making the game appear to be skipped.
if ($needNamePatch) {
    $newMethod = @'
        public static string RemoveSpecialCharacters(string str)
        {
            if (string.IsNullOrEmpty(str))
                return "unlocker";

            // Preserve Unicode letters and digits (Chinese, Japanese, Korean, Russian, Arabic, etc.);
            // remove only characters invalid in filenames.
            StringBuilder sb = new StringBuilder(str.Length);
            foreach (char c in str)
            {
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.')
                    sb.Append(c);
                else if (char.IsWhiteSpace(c))
                    sb.Append(' ');
            }

            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length == 0)
                s = "unlocker";
            if (s.Length > 100)
                s = s.Substring(0, 100).TrimEnd('.', ' ');

            // Windows reserves these device names; using one as a filename fails.
            string[] reserved = { "CON", "PRN", "AUX", "NUL",
                                  "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                                  "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            if (Array.IndexOf(reserved, s.ToUpperInvariant()) >= 0)
                s = "_" + s;

            return s;
        }
'@
    try {
        $src = Replace-CSharpMethod -Source $src `
            -Signature 'public static string RemoveSpecialCharacters(string str)' `
            -NewText $newMethod
        Write-Ok 'RemoveSpecialCharacters now preserves Unicode'
    } catch {
        Write-Warn2 "Filename patch skipped: $($_.Exception.Message)"
    }
} else {
    Write-Ok 'Filename patch already present; skipping'
}

# --- 3.3 FTP port: 1337 -> 2121 ---
# 1337 is the port for the legacy standalone FTP payload (XVortex); GoldHEN's built-in FTP uses 2121.
# Unless that old payload is also running, a hard-coded 1337 cannot connect.
$needFtpPortPatch = ($src -match ':1337/')
if ($needFtpPortPatch) {
    $n = ([regex]::Matches($src, ':1337/')).Count
    $src = $src -replace ':1337/', ':2121/'
    Write-Ok "FTP port 1337 -> 2121 ($n occurrence(s))"
} else {
    Write-Ok 'FTP port is already 2121 or has been changed; skipping'
}

# --- 3.4 Directory listing parsing ---
# The original splits on single spaces, expects exactly 9/10 fields, and reads fixed indexes.
# Dates such as `Jan  1` can introduce empty fields, making the count alternate between 9 and 10.
# If it does not match, the whole directory is silently skipped (empty catch), appearing as
# "connected but no games found".
# New behavior: require only >= 9 fields and always use the last field as the directory name.
$needFtpListPatch = ($src -match 'splitt\[8\]|splitt\[9\]')
if ($needFtpListPatch) {
    $c8 = ([regex]::Matches($src, 'splitt\[8\]')).Count
    $c9 = ([regex]::Matches($src, 'splitt\[9\]')).Count

    if ($c8 -ne 5 -or $c9 -ne 2) {
        Write-Warn2 "splitt[8]=$c8, splitt[9]=$c9; expected 5/2, skipping listing patch"
    } else {
        $src = $src -replace 'splitt\[9\]', 'splitt[splitt.Length - 1]'
        $src = $src -replace 'splitt\[8\]', 'splitt[splitt.Length - 1]'
        # While relaxing the field count, exclude . / .. so they are not used as a "user" or "game" in paths.
        $src = $src -replace 'if \(splitt\.Length == 10\)//only do this when 10 items in array',
                             'if (splitt.Length >= 9 && splitt[splitt.Length - 1] != "." && splitt[splitt.Length - 1] != "..")   // Patch: relax field count; skip . and ..'
        $src = $src -replace 'if \(splitt\.Length == 9\)//only do this when 10 items in array',
                             'if (splitt.Length >= 9 && splitt[splitt.Length - 1] != "." && splitt[splitt.Length - 1] != "..")   // Patch: same as above'
        Write-Ok 'FTP directory listing parsing relaxed (also skips . / ..)'
    }
} else {
    Write-Ok 'Directory listing patch already present; skipping'
}

# --- 3.5 DownloadFile error handling ---
# The original had no try/catch or timeout. If any file was unavailable (e.g.
# /user/home/<uid>/username.dat does not exist on 14.00), FTP 550 propagated through
# backgroundWorker1_DoWork and aborted the entire game-list scan.
$needDownloadPatch = ($src -notmatch 'Patch: FTP file unavailable')
if ($needDownloadPatch) {
    $newDownload = @'
        private byte[] DownloadFile(string ftpSourceFilePath)
        {
            // Patch: do not throw on failure (one 550 would otherwise abort the scan),
            // and retry 3 times — HEN on 14.00 is unstable and occasional timeouts are common.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    FtpWebRequest request = (FtpWebRequest)WebRequest.Create(ftpSourceFilePath);
                    request.Credentials = new NetworkCredential("anonymous", "janeDoe@contoso.com");
                    request.Method = WebRequestMethods.Ftp.DownloadFile;
                    request.UsePassive = true;
                    request.UseBinary = true;
                    request.Timeout = 20000;
                    request.ReadWriteTimeout = 20000;

                    using (FtpWebResponse response = (FtpWebResponse)request.GetResponse())
                    using (Stream reader = response.GetResponseStream())
                    {
                        return ReadFully(reader);
                    }
                }
                catch
                {
                    if (attempt == 2)
                        return new byte[0];
                    System.Threading.Thread.Sleep(300);
                }
            }
            return new byte[0];
        }
'@
    try {
        $src = Replace-CSharpMethod -Source $src `
            -Signature 'private byte[] DownloadFile(string ftpSourceFilePath)' `
            -NewText $newDownload
        Write-Ok 'DownloadFile now handles failures, retries 3 times, and has a 20-second timeout'
    } catch {
        Write-Warn2 "DownloadFile patch skipped: $($_.Exception.Message)"
    }
} else {
    Write-Ok 'DownloadFile patch already present; skipping'
}

# --- 3.55 Inject LogLine first (required by the later logging changes) ---
$needLogMethod = ($src -notmatch 'Patch: scan logging')
if ($needLogMethod) {
    $logMethod = @'
        // Patch: write scan logs to trophylog.txt beside the exe.
        public static void LogLine(string s)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "trophylog.txt"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine);
            }
            catch { }
        }
'@
    try {
        $src = Insert-AfterCSharpMethod -Source $src -Signature 'public static string AppCommonPath()' -Text $logMethod
        Write-Ok 'Injected LogLine method'
    } catch {
        Write-Warn2 "Failed to inject LogLine: $($_.Exception.Message)"
        $needLogMethod = $false
    }
} else {
    Write-Ok 'LogLine already exists; skipping'
}

# --- 3.56 Rewrite backgroundWorker1_DoWork: scan multiple directories and log each entry ---
# Previously, only /system_data/priv/appmeta/ was scanned, and gamelist.Add() ran only if
# param.sfo, nptitle.dat, npbind.dat, and TROPHY.TRP were all retrieved and both parses succeeded.
# Any failure silently dropped the game (empty catch), causing "connected but incomplete list".
# Now scan all candidate directories, deduplicate by TitleId, and log every entry to trophylog.txt.
$hasDoWork = $src.Contains('private void backgroundWorker1_DoWork(object sender, DoWorkEventArgs e)')
$needDoWorkPatch = ($src -notmatch 'Patch: scan both appmeta directories') -and $hasDoWork
if (-not $hasDoWork) {
    Write-Warn2 'backgroundWorker1_DoWork not found; skipping scan rewrite (other patches are unaffected)'
}
if ($needDoWorkPatch) {
    $newDoWork = @'
        // Patch: scan both appmeta directories and log each entry.
        private void backgroundWorker1_DoWork(object sender, DoWorkEventArgs e)
        {
            try
            {
                gamelist = new List<GameInfo>();

                string host = textBox1.Text.Trim();
                string root = "ftp://" + host + ":2121/";
                LogLine("=== Connecting to host " + host + " ===");
                UpdateProgress("Connecting " + host);

                // appmeta is mounted at different locations across firmware and install targets
                // (internal / external / USB drives). Previously only the first location was
                // scanned, so games installed on /mnt/ext0 were invisible (the logs showed ext0
                // mounts). This directly caused games to be missing from the list and logs.
                string[] dirs = new string[]
                {
                    "system_data/priv/appmeta/",
                    "user/appmeta/",
                    "mnt/ext0/user/appmeta/",
                    "mnt/ext1/user/appmeta/",
                    "mnt/usb0/user/appmeta/",
                    "mnt/usb1/user/appmeta/",
                    "appmeta/"
                };

                int total = 0, added = 0, dup = 0;
                System.Collections.Generic.HashSet<string> seen =
                    new System.Collections.Generic.HashSet<string>();

                foreach (string dir in dirs)
                {
                    string url = root + dir;
                    int entries = 0, ok = 0, raw = 0;

                    try
                    {
                        LogLine("=== Starting appmeta scan === " + dir);

                        FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                        req.Credentials = new NetworkCredential("anonymous", "janeDoe@contoso.com");
                        req.Method = WebRequestMethods.Ftp.ListDirectoryDetails;
                        req.UsePassive = true;
                        req.Timeout = 20000;

                        using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                        {
                            string line;
                            while ((line = sr.ReadLine()) != null)
                            {
                                raw++;
                                if (!LooksLikeDir(line)) continue;
                                string name = LastField(line);
                                if (name.Length == 0 || name == "." || name == "..") continue;

                                entries++;
                                total++;
                                LogLine("Listing " + dir + " -> " + name);

                                try
                                {
                                    GameInfo info = new GameInfo();
                                    UpdateProgress("Game found " + name);

                                    byte[] paramsfo = DownloadFile(url + name + "/param.sfo");
                                    if (paramsfo.Length == 0)
                                        throw new Exception("Could not retrieve param.sfo");

                                    info.param = paramsfo;
                                    var sfofile = PS4_Tools.PKG.SceneRelated.PARAM_SFO.Get_Param_SFO(info.param);
                                    info.TitleId = sfofile.TitleID;
                                    info.Title = sfofile.Title;
                                    info.ContentID = sfofile.ContentID;

                                    if (string.IsNullOrEmpty(info.TitleId))
                                        throw new Exception("TITLE_ID missing from param.sfo");

                                    if (seen.Contains(info.TitleId))
                                    {
                                        dup++;
                                        LogLine("Skipping duplicate " + info.TitleId + " (" + name + ")");
                                        continue;
                                    }

                                    info.nptitle = DownloadFile(url + name + "/nptitle.dat");
                                    info.npbind = DownloadFile(url + name + "/npbind.dat");
                                    if (info.npbind.Length == 0)
                                        throw new Exception("Could not retrieve npbind.dat");

                                    var bindinfo = new PS4_Tools.PKG.SceneRelated.NP_Bind(info.npbind);
                                    string tmpurl = root + "user/trophy/conf/" + bindinfo.Nptitle + "/";
                                    info.TrophyFile = DownloadFile(tmpurl + "TROPHY.TRP");
                                    if (info.TrophyFile.Length == 0)
                                        throw new Exception("Could not retrieve TROPHY.TRP (npcommid=" + bindinfo.Nptitle + ")");

                                    seen.Add(info.TitleId);
                                    gamelist.Add(info);
                                    added++;
                                    ok++;
                                    LogLine("OK   " + info.Title + "  " + info.TitleId);
                                }
                                catch (Exception ex)
                                {
                                    // Patch: record the reason for skipping instead of silently dropping the entry.
                                    UpdateProgress("Skip " + name + " : " + ex.Message);
                                    LogLine("Skipping " + name + " : " + ex.Message);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogLine("Directory unavailable " + dir + " : " + ex.Message);
                    }

                    LogLine("--- " + dir + " raw lines=" + raw + " directory lines=" + entries + " succeeded=" + ok + " ---");
                }

                LogLine("=== Complete: entries=" + total + " added=" + added + " duplicates=" + dup + " skipped=" + (total - added - dup) + " ===");
                UpdateProgress("Found " + added + " games, skipped " + (total - added - dup) + " (see trophylog.txt)");
            }
            catch (Exception ex)
            {
                LogLine("Fatal error: " + ex.ToString());
                MessageBox.Show("Error " + ex.Message, "Error while loading game data");
            }
        }
'@
    $src = Replace-CSharpMethod -Source $src `
        -Signature 'private void backgroundWorker1_DoWork(object sender, DoWorkEventArgs e)' `
        -NewText $newDoWork

    # Two parsing helpers: recognize both ls -l and MLSD listing formats.
    $helpers = @'
        // Patch: match directory entries only.
        private static bool LooksLikeDir(string line)
        {
            if (string.IsNullOrEmpty(line)) return false;
            string t = line.Trim();
            if (t.Length == 0) return false;
            if (t[0] == 'd') return true;
            if (t.StartsWith("type=dir", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Patch: always use the last field as the directory name (ls dates can shift fields, invalidating fixed indexes).
        private static string LastField(string line)
        {
            string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "";
            return parts[parts.Length - 1].Trim();
        }
'@
    try {
        $src = Insert-AfterCSharpMethod -Source $src -Signature 'public static void LogLine(string s)' -Text $helpers
    } catch {
        Write-Warn2 "Failed to inject helper methods: $($_.Exception.Message)"
    }

    Write-Ok 'Rewrote DoWork: scan three directories, deduplicate by TitleId, and log each entry'
} else {
    Write-Ok 'DoWork already supports multiple directories; skipping'
}

# --- 3.57 Scan-complete callback: clear before filling ---
# The original only called comboBox1.Items.Add(), never Clear. Each connection added the list
# again, so a game appeared N times. Also deduplicate by title (entries with the same title in
# different regions make gamelist.Single(...) in comboBox1_SelectedIndexChanged throw).
$needUiPatch = ($src -notmatch 'Patch: clear list before each scan')
if ($needUiPatch) {
    $newCompleted = @'
        private void backgroundWorker1_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            // Patch: clear the list before every scan to avoid accumulating duplicates.
            comboBox1.Items.Clear();

            System.Collections.Generic.HashSet<string> titles =
                new System.Collections.Generic.HashSet<string>();
            for (int i = 0; i < gamelist.Count; i++)
            {
                if (!titles.Add(gamelist[i].Title)) continue;
                comboBox1.Items.Add(gamelist[i].Title);
            }
            LogLine("Added to UI: " + comboBox1.Items.Count + " entries (gamelist=" + gamelist.Count + ")");

            if (gamelist.Count != 0)
            {
                comboBox1.SelectedIndex = 0;
            }

            pnlProgress.Visible = false;
        }
'@
    try {
        $src = Replace-CSharpMethod -Source $src `
            -Signature 'private void backgroundWorker1_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)' `
            -NewText $newCompleted
        Write-Ok 'List callback now clears first and deduplicates by title'
    } catch {
        Write-Warn2 "List callback patch skipped: $($_.Exception.Message)"
    }

    # Single() throws InvalidOperationException when titles repeat; replace with FirstOrDefault().
    $before = $src
    $src = $src -replace 'gamelist\.Single\(', 'gamelist.FirstOrDefault('
    if ($src -ne $before) { Write-Ok 'gamelist.Single -> FirstOrDefault (prevents crashes on duplicate titles)' }
} else {
    Write-Ok 'List callback patch already present; skipping'
}

# --- 3.58 Write param.sfo TITLE as UTF-8 ---
# Strings in PS4 param.sfo are UTF-8, but PS4_Tools PARAM_SFO.SaveSFO() writes using the system
# ANSI code page (GBK on Chinese Windows). A title such as "Unlocker for a Japanese game" would
# be corrupted when saved, breaking the app name in XMB and the pkg filename.
# Use SfoUtil to rewrite TITLE as UTF-8 (read back to verify; preserve the original file on failure).
$needSfoTitlePatch = ($src -notmatch 'Patch: read the original param.sfo title as UTF-8')
if ($needSfoTitlePatch) {
    $anchor = '    //save the title as Unlocker For'
    $before = $src
    $inject = "    // Patch: read the original param.sfo title as UTF-8 (sfo.Title was decoded by the library using ANSI)`r`n" +
              "    string realTitle = SfoUtil.Enabled ? SfoUtil.GetString(result.param, `"TITLE`") : sfo.Title;`r`n" +
              "    if (string.IsNullOrEmpty(realTitle)) realTitle = sfo.Title;`r`n`r`n" +
              $anchor
    $src = $src.Replace($anchor, $inject)
    if ($src -eq $before) { Write-Warn2 'Could not find "//save the title as Unlocker For"; skipping title encoding patch' }

    $before = $src
    $src = $src.Replace('tempitem.Value = "Unlocker for " + sfo.Title;',
                        'tempitem.Value = "Unlocker for " + realTitle;')
    if ($src -eq $before) { Write-Warn2 'Could not find TITLE assignment line' }

    $saveCall = 'sfo.SaveSFO(sfo, AppCommonPath() + @"CONTENTS\sce_sys\param.sfo");'
    $before = $src
    $src = $src.Replace($saveCall, $saveCall + "`r`n" +
        "    // Patch: SaveSFO writes strings as ANSI, corrupting non-English titles; rewrite TITLE as UTF-8`r`n" +
        "    try`r`n" +
        "    {`r`n" +
        "        SfoUtil.SetString(AppCommonPath() + @`"CONTENTS\sce_sys\param.sfo`", `"TITLE`", `"Unlocker for `" + realTitle);`r`n" +
        "        LogLine(`"Title written as UTF-8: Unlocker for `" + realTitle);`r`n" +
        "    }`r`n" +
        "    catch (Exception ex)`r`n" +
        "    {`r`n" +
        "        LogLine(`"Title correction failed (keeping original): `" + ex.Message);`r`n" +
        "    }")
    if ($src -eq $before) { Write-Warn2 'Could not find sfo.SaveSFO call' }

    # Also use the correct title for the pkg filename to prevent filename corruption.
    $before = $src
    $src = $src.Replace('RemoveSpecialCharacters(sfo.Title)', 'RemoveSpecialCharacters(realTitle)')
    if ($src -eq $before) { Write-Warn2 'Could not find sfo.Title in filename expression' }

    Write-Ok 'Title is now written as UTF-8 (including the pkg filename)'
} else {
    Write-Ok 'Title encoding patch already present; skipping'
}

# --- 3.585 (disabled) Keep pkg filenames unchanged ---
# Filenames were previously changed to ASCII-only; testing confirmed non-ASCII filenames install
# correctly on PS4. Since the change is unnecessary, do not introduce another variable.
# `TitleIdUtil.SafePkgName` is retained as a fallback.

# --- 3.59 CONTENT_ID validation ---
# A common reason the PS4 rejects a pkg is a mismatch between the middle segment of CONTENT_ID
# and TITLE_ID. The original code uses tempitem.Value.Replace(sfo.TitleID, ...), but sfo.TitleID
# may already have been changed in the loop (depending on library caching), making Replace a
# no-op. The result is TITLE_ID=XDPX12345 while CONTENT_ID remains CUSA04893, and installation is
# rejected. Read and verify both values before packaging; rebuild CONTENT_ID from TITLE_ID if needed.
$needCidBlock = ($src -notmatch 'Patch: CONTENT_ID validation')
$needPkgBlock = ($src -notmatch 'pkg not generated')
$needCidCheck = ($needCidBlock -or $needPkgBlock)
if ($needCidCheck) {
    $cidBlock = @'
    // Patch: validate CONTENT_ID — its middle segment must match TITLE_ID or PS4 rejects installation.
    try
    {
        string sfoPath = AppCommonPath() + @"CONTENTS\sce_sys\param.sfo";
        byte[] sfoBytes = File.ReadAllBytes(sfoPath);
        string tidNow = SfoUtil.GetString(sfoBytes, "TITLE_ID");
        string cidNow = SfoUtil.GetString(sfoBytes, "CONTENT_ID");
        LogLine("param.sfo validation: TITLE_ID=" + tidNow + "  CONTENT_ID=" + cidNow);

        if (!string.IsNullOrEmpty(tidNow) && !string.IsNullOrEmpty(cidNow))
        {
            string[] seg = cidNow.Split('-');
            if (seg.Length >= 3 && seg[1].Replace("_00", "") != tidNow)
            {
                string fixedCid = seg[0] + "-" + tidNow + "_00-" + seg[2];
                if (SfoUtil.CidFixEnabled)
                {
                    SfoUtil.SetString(sfoPath, "CONTENT_ID", fixedCid);
                    sfo = new Param_SFO.PARAM_SFO(sfoPath);
                    LogLine("CONTENT_ID did not match TITLE_ID; rebuilt as " + fixedCid);
                }
                else
                {
                    // Log without modifying by default: the original tool's Replace-based CONTENT_ID
                    // change is verified to install correctly; another modification could damage the format.
                    LogLine("CONTENT_ID did not match TITLE_ID (unchanged by default; set cidfix=1 in unlocker.ini to fix): suggested value " + fixedCid);
                }
            }
        }
    }
    catch (Exception ex)
    {
        LogLine("param.sfo validation failed: " + ex.Message);
    }

'@
    $anchorGp4 = '    UpdateProgress("Creating GP4 Project");'
    if ($needCidBlock) {
    $before = $src
    $src = $src.Replace($anchorGp4, $cidBlock + $anchorGp4)
    if ($src -eq $before) { Write-Warn2 'Could not find "Creating GP4 Project"; CONTENT_ID validation was not inserted' }
    }

    $pkgBlock = @'
    // Patch: confirm that orbis-pub-cmd actually produced a pkg (failures are visible here).
    try
    {
        string builtPkg = saveFileDialog1.SelectedPath + @"\" + sfo.ContentID + "-A" + sfo.APP_VER.Replace(".", "") + "-V" + version.Replace(".", "") + ".pkg";
        if (File.Exists(builtPkg))
            LogLine("pkg created: " + builtPkg + "  (" + new FileInfo(builtPkg).Length + " bytes)");
        else
            LogLine("pkg not generated; orbis-pub-cmd may have failed: " + builtPkg);
    }
    catch (Exception ex)
    {
        LogLine("Failed to check pkg: " + ex.Message);
    }

'@
    $anchorRename = '    UpdateProgress("Renaming PKG");'
    if ($needPkgBlock) {
    $before = $src
    $src = $src.Replace($anchorRename, $anchorRename + "`r`n" + $pkgBlock)
    if ($src -eq $before) { Write-Warn2 'Could not find "Renaming PKG"; pkg existence check was not inserted' }
    }

    Write-Ok 'Added CONTENT_ID validation and pkg output check'
} else {
    Write-Ok 'CONTENT_ID validation already present; skipping'
}

# --- 3.60 Manually add a game (read all four files at once) ---
# The original program already had a manual mode (pnlManual + btnParam/btnTrophy/btnNptitle/btnNpBind),
# but panel visibility depends on Properties.Settings.Default.AppType, which defaults to FTP.
# Many users could not see the entry point, and opening four file dialogs was cumbersome.
# Add Ctrl+M to select one folder and read param.sfo / nptitle.dat / npbind.dat / trophy00.trp
# at once, add it to the list and select it; then use the existing "Build PKG" action.
# Ctrl+1/2/3 switches among the FTP / Manual / PKG panels.
$needManualAdd = ($src -notmatch 'Patch: Ctrl\+M')
if ($needManualAdd) {
    $newLoad = @'
        private void Form1_Load(object sender, EventArgs e)
        {
            switch (Properties.Settings.Default.AppType)
            {
                case "FTP":
                    pnlFTP.Visible = true;
                    break;
                case "Manual":
                    pnlManual.Visible = true;
                    break;
                case "PKG":
                    pnlPKG.Visible = true;
                    break;
                default:
                    pnlFTP.Visible = true;
                    break;
            }

            // Patch: Ctrl+M adds a game from a folder; Ctrl+1/2/3 switches panels.
            this.KeyPreview = true;
            this.KeyDown += Patched_KeyDown;
            LogLine("Shortcuts: Ctrl+M adds a game; Ctrl+1/2/3 switches FTP/Manual/PKG panels");
        }

        private void Patched_KeyDown(object sender, KeyEventArgs e)
        {
            if (!e.Control)
                return;

            if (e.KeyCode == Keys.M)
            {
                AddGameFromFolder();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D1)
            {
                ShowPanel(0);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D2)
            {
                ShowPanel(1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D3)
            {
                ShowPanel(2);
                e.Handled = true;
            }
        }

        private void ShowPanel(int which)
        {
            pnlFTP.Visible = (which == 0);
            pnlManual.Visible = (which == 1);
            pnlPKG.Visible = (which == 2);
        }

        // Select a folder and read param.sfo / nptitle.dat / npbind.dat / trophy00.trp at once.
        // The layout can vary; the files are found in the selected folder or its sce_sys subdirectory.
        public void AddGameFromFolder()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select a folder containing param.sfo / nptitle.dat / npbind.dat / trophy00.trp";
                if (dlg.ShowDialog() != DialogResult.OK)
                    return;

                string dir = dlg.SelectedPath;

                try
                {
                    string pParam = GameFile.Find(dir, "param.sfo");
                    string pNptitle = GameFile.Find(dir, "nptitle.dat");
                    string pNpbind = GameFile.Find(dir, "npbind.dat");
                    string pTrophy = GameFile.Find(dir, "trophy00.trp");
                    if (pTrophy == null) pTrophy = GameFile.Find(dir, "trophy.trp");
                    if (pTrophy == null) pTrophy = GameFile.Find(dir, "TROPHY.TRP");

                    if (pParam == null) throw new Exception("param.sfo not found in folder");
                    if (pNptitle == null) throw new Exception("nptitle.dat not found in folder");
                    if (pNpbind == null) throw new Exception("npbind.dat not found in folder");
                    if (pTrophy == null) throw new Exception("trophy00.trp / trophy.trp / TROPHY.TRP not found in folder");

                    byte[] param = File.ReadAllBytes(pParam);
                    var sfo = PS4_Tools.PKG.SceneRelated.PARAM_SFO.Get_Param_SFO(param);
                    if (string.IsNullOrEmpty(sfo.TitleID))
                        throw new Exception("TITLE_ID missing from param.sfo");

                    GameInfo info = new GameInfo();
                    info.param = param;
                    info.TrophyFile = File.ReadAllBytes(pTrophy);
                    info.nptitle = File.ReadAllBytes(pNptitle);
                    info.npbind = File.ReadAllBytes(pNpbind);
                    info.Title = sfo.Title;
                    info.TitleId = sfo.TitleID;
                    info.ContentID = sfo.ContentID;

                    gamelist.Add(info);

                    if (!comboBox1.Items.Contains(info.Title))
                        comboBox1.Items.Add(info.Title);
                    comboBox1.SelectedItem = info.Title;

                    LogLine("Manually added: " + info.Title + "  " + info.TitleId + "  Source: " + dir);
                    MessageBox.Show("Added: " + info.Title + "\r\nTitle ID: " + info.TitleId
                        + "\r\n\r\nClick Build PKG to continue.", "Add Game");
                }
                catch (Exception ex)
                {
                    LogLine("Manual add failed: " + ex.Message);
                    MessageBox.Show("Add failed: " + ex.Message, "Add Game");
                }
            }
        }
'@
    try {
        $src = Replace-CSharpMethod -Source $src `
            -Signature 'private void Form1_Load(object sender, EventArgs e)' `
            -NewText $newLoad
        Write-Ok 'Added Ctrl+M manual game-add shortcut'
    } catch {
        Write-Warn2 "Manual-add patch skipped: $($_.Exception.Message)"
    }
} else {
    Write-Ok 'Manual-add shortcut already exists; skipping'
}

# --- 3.6 Make skipped entries visible ---
# Form1.cs has five empty catch (Exception ex) { } blocks; only the one in the appmeta loop
# can access splitt. Replace only the first matching block and do not reference splitt (avoids CS0103).
$needSkipLogPatch = ($src -notmatch 'Patch: log skipped entries')
if ($needSkipLogPatch) {
    # Important: do not select the first empty catch; there are five, and only the appmeta one
    # can access splitt. Locate it using the appmeta-specific "!= \"..\"" check (the last one),
    # then find the first catch after it.
    $rx     = [regex]'(?s)catch \(Exception ex\)\s*\{\s*\}'
    $anchor = 'splitt[splitt.Length - 1] != ".."'
    $ai     = $src.LastIndexOf($anchor)

    if ($ai -lt 0) {
        Write-Warn2 'Could not find appmeta ".." check; skip-reason patch not applied'
    } else {
        $cm = $rx.Match($src.Substring($ai))
        if (-not $cm.Success) {
            Write-Warn2 'No empty catch after that check; skip-reason patch not applied'
        } else {
            if ($needLogMethod) {
                $repl = "catch (Exception ex)`r`n                {`r`n                    UpdateProgress(`"Patch: log skipped entries `" + ex.Message);`r`n                    LogLine(`"Skipping: `" + ex.Message);`r`n                }"
            } else {
                $repl = "catch (Exception ex)`r`n                {`r`n                    UpdateProgress(`"Patch: log skipped entries `" + ex.Message);`r`n                }"
            }
            $start = $ai + $cm.Index
            $src = $src.Substring(0, $start) + $repl + $src.Substring($start + $cm.Length)
            Write-Ok 'Skipped games will have a logged reason (updated the appmeta catch block)'
        }
    }
} else {
    Write-Ok 'Skip-reason logging already present; skipping'
}

# --- 3.7 Scan log file ---
# The progress bar updates too quickly to read; write a log file beside the exe.
# Note: the LogLine method is injected in 3.55; this section only adds call sites.
$needLogPatch = ($src -notmatch '=== Starting appmeta scan ===')
if ($needLogPatch) {
    # Mark the start of scanning.
    $before = $src
    $src = $src -replace '(url = "ftp://" \+ textBox1\.Text \+ ":2121/system_data/priv/appmeta/";)',
        "LogLine(`"=== Starting appmeta scan ===`");`r`n            `$1"
    if ($src -eq $before) { Write-Warn2 'Could not find appmeta URL assignment; the log will be missing its start marker' }

    # Log each successfully parsed game.
    $before = $src
    $src = $src -replace 'info\.ContentID = sfofile\.ContentID;',
        "info.ContentID = sfofile.ContentID;`r`n                    LogLine(`"OK   `" + info.Title + `"  `" + info.TitleId);"
    if ($src -eq $before) { Write-Warn2 'Could not find info.ContentID assignment; the log will be missing success records' }

    Write-Ok 'Scan results will be written to trophylog.txt'
} else {
    Write-Ok 'Scan logging call sites already present; skipping'
}

# ---------- 4. Fix references (optional) ----------
# The original csproj has two references that prevent builds in a clean environment:
#   1) PARAM.SFO HintPath points to the author's ..\..\..\..\GitHub\PS3Tools\...
#   2) ProjectReference points to ..\PS4_Tools\PS4_Tools.csproj, which is absent from the repository.
# Replace both with prebuilt DLLs from bin\Release.
if ($ReferenceDir) {
    Write-Step "Fixing csproj references -> $ReferenceDir"

    $ps4ToolsDll = Join-Path $ReferenceDir 'PS4_Tools.dll'
    $paramSfoDll = Join-Path $ReferenceDir 'PARAM.SFO.dll'
    if (-not (Test-Path $ps4ToolsDll)) { throw "Not found: $ps4ToolsDll" }
    if (-not (Test-Path $paramSfoDll)) { throw "Not found: $paramSfoDll" }

    [xml]$doc = Get-Content $csproj -Raw -Encoding UTF8
    $msbNs = 'http://schemas.microsoft.com/developer/msbuild/2003'
    $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $ns.AddNamespace('m', $msbNs)

    $ref = $doc.SelectSingleNode("//m:Reference[@Include='PARAM.SFO']", $ns)
    if ($ref) {
        $hp = $ref.SelectSingleNode('m:HintPath', $ns)
        if (-not $hp) {
            # The namespace is required; otherwise it becomes xmlns="" and MSBuild ignores the node.
            $hp = $doc.CreateElement('HintPath', $msbNs)
            [void]$ref.AppendChild($hp)
        }
        $hp.InnerText = $paramSfoDll
        Write-Ok 'PARAM.SFO reference now points to the local DLL'
    } else {
        Write-Warn2 'PARAM.SFO reference node not found'
    }

    $pr = $doc.SelectSingleNode('//m:ProjectReference', $ns)
    if ($pr) {
        $node = $doc.CreateElement('Reference', $msbNs)
        $node.SetAttribute('Include', 'PS4_Tools')
        $hp = $doc.CreateElement('HintPath', $msbNs)
        $hp.InnerText = $ps4ToolsDll
        [void]$node.AppendChild($hp)
        [void]$pr.ParentNode.ReplaceChild($node, $pr)
        Write-Ok 'Replaced ProjectReference with a reference to PS4_Tools.dll'
    } else {
        Write-Ok 'No ProjectReference; skipping'
    }

    $doc.Save($csproj)
}

# ---------- 5. Back up and write changes ----------
if ($needTitlePatch -or $needNamePatch -or $needFtpPortPatch -or $needFtpListPatch -or $needDownloadPatch -or $needSkipLogPatch -or $needLogPatch -or $needLogMethod -or $needDoWorkPatch -or $needUiPatch -or $needSfoTitlePatch -or $needCidCheck) {
    $bak = "$form.bak"
    if (-not (Test-Path $bak)) {
        Copy-Item $form $bak
        Write-Ok "Backed up to $bak"
    }

    [System.IO.File]::WriteAllText($form, $src, [System.Text.Encoding]::UTF8)
    Write-Ok 'Form1.cs patch complete'
}

Write-Host ''
Write-Host 'Next: run build.bat or open TrophyUnlocker.csproj in Visual Studio to build' -ForegroundColor Cyan
