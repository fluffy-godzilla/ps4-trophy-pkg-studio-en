# Verify FTP / scan rewrite patches: port, multi-directory scanning, per-entry logging, Unicode filenames
#
# The sample structure intentionally mirrors the real source:
#   - newpkgid / sfo are in backgroundWorker2_DoWork (the method that creates the PKG)
#   - backgroundWorker1_DoWork performs FTP scanning
$ErrorActionPreference = 'Stop'
$tmp = Join-Path $env:TEMP ("tup-ftp-" + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path (Join-Path $tmp 'TrophyUnlocker') -Force | Out-Null

$form = @'
using System;
namespace TrophyUnlocker
{
    public partial class Form1 : Form
    {
        private void backgroundWorker2_DoWork(object sender, DoWorkEventArgs e)
        {
            string newpkgid = "XDPX30000_00";
            var sfo = new Param_SFO.PARAM_SFO(AppCommonPath() + @"CONTENTS\sce_sys\param.sfo");
            string tmpcontentid = sfo.ContentID;

            //save the title as Unlocker For
            for (int i = 0; i < sfo.Tables.Count; i++)
            {
                if (sfo.Tables[i].Name == "TITLE")
                {
                    var tempitem = sfo.Tables[i];
                    tempitem.Value = "Unlocker for " + sfo.Title;
                    sfo.Tables[i] = tempitem;
                }
                if (sfo.Tables[i].Name == "TITLE_ID")
                {
                    var tempitem = sfo.Tables[i];
                    tempitem.Value = newpkgid.Replace("_00", "");
                    sfo.Tables[i] = tempitem;
                }
            }
            sfo.SaveSFO(sfo, AppCommonPath() + @"CONTENTS\sce_sys\param.sfo");

            sfo = new Param_SFO.PARAM_SFO(AppCommonPath() + @"CONTENTS\sce_sys\param.sfo");
            UpdateProgress("Creating GP4 Project");
            string version = "01.00";
            UpdateProgress("Renaming PKG");

            if (File.Exists(saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg"))
            {
                File.Delete(saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg");
            }
            File.Move(saveFileDialog1.SelectedPath + @"\a.pkg",
                      saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg");
        }

        private void backgroundWorker1_DoWork(object sender, DoWorkEventArgs e)
        {
            try
            {
                gamelist = new List<GameInfo>();
                string url = "ftp://" + textBox1.Text + ":1337/user/home/";
                url = "ftp://" + textBox1.Text + ":1337/system_data/priv/appmeta/";
                string tmpurl = "ftp://" + textBox1.Text + ":1337/user/trophy/conf/" + bindinfo.Nptitle + "/";

                var splitt = line.Split(' ');
                if (splitt.Length == 10)//only do this when 10 items in array
                {
                    byte[] userinfo = DownloadFile(url + splitt[9] + "/username.dat");
                    info.UserId = splitt[9];
                }

                if (splitt.Length == 9)//only do this when 10 items in array
                {
                    if (splitt[8] != "..")
                    {
                        try
                        {
                            GameInfo info = new GameInfo();
                            UpdateProgress("Game found " + splitt[8]);
                            byte[] paramsfo = DownloadFile(url + splitt[8] + "/param.sfo");
                            info.nptitle = DownloadFile(url + splitt[8] + "/nptitle.dat");
                            info.npbind = DownloadFile(url + splitt[8] + "/npbind.dat");
                            gamelist.Add(info);
                            var sfofile = PARAM_SFO.Get_Param_SFO(paramsfo);
                            info.ContentID = sfofile.ContentID;
                        }
                        catch (Exception ex)
                        {
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error " + ex.Message, "Error while loading game data");
            }
        }

        private void backgroundWorker1_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            for (int i = 0; i < gamelist.Count; i++)
            {
                comboBox1.Items.Add(gamelist[i].Title);
            }
            if (gamelist.Count != 0)
            {
                comboBox1.SelectedIndex = 0;
            }

            pnlProgress.Visible = false;
        }

        private void comboBox1_SelectedIndexChanged(object sender, EventArgs e)
        {
            var result = gamelist.Single(s => s.Title == comboBox1.SelectedItem);
            label8.Text = result.Title;
        }

        public static string AppCommonPath()
        {
            return "x";
        }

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
                default:
                    pnlFTP.Visible = true;
                    break;
            }
        }

        public static string RemoveSpecialCharacters(string str)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in str)
            {
                if ((c >= '0' && c <= '9') || c == '.' || c == '_' || c == ' ')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private byte[] DownloadFile(string ftpSourceFilePath)
        {
            FtpWebRequest request = (FtpWebRequest)WebRequest.Create(ftpSourceFilePath);
            request.Credentials = new NetworkCredential("anonymous", "janeDoe@contoso.com");
            request.Method = WebRequestMethods.Ftp.DownloadFile;
            request.UsePassive = true;

            Stream reader = request.GetResponse().GetResponseStream();
            byte[] buffer = ReadFully(reader);
            return buffer;
        }
    }
}
'@

Set-Content (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Value $form -Encoding UTF8
Write-Host "Temporary repository: $tmp" -ForegroundColor DarkGray

& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-patch.ps1') -RepoPath $tmp
if ($LASTEXITCODE -ne 0) { throw "Execution failed, exit=$LASTEXITCODE" }

$p = Get-Content (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Raw

Write-Host "`n=== Structural checks ===" -ForegroundColor Cyan
$checks = @(
  @{ N=':1337/ removed';                 Pass = ($p -notmatch ':1337/') },
  @{ N='Port changed to 2121';           Pass = ($p -match ':2121/') },
  @{ N='user/appmeta/ scanned';          Pass = ($p -match '"user/appmeta/"') },
  @{ N='appmeta/ scanned';               Pass = ($p -match '"appmeta/"') },
  @{ N='ext0 external drive scanned';    Pass = ($p -match '"mnt/ext0/user/appmeta/"') },
  @{ N='DoWork rewritten';               Pass = ($p -match 'Patch: scan both appmeta directories') },
  @{ N='List cleared before scan';       Pass = ($p -match 'Patch: clear list before each scan') },
  @{ N='Items.Clear appears once';       Pass = (([regex]::Matches($p, 'comboBox1\.Items\.Clear\(\)')).Count -eq 1) },
  @{ N='Items.Add present (callback + manual)'; Pass = (([regex]::Matches($p, 'comboBox1\.Items\.Add')).Count -ge 1) },
  @{ N='Single replaced with FirstOrDefault'; Pass = ($p -notmatch 'gamelist\.Single\(' -and $p -match 'gamelist\.FirstOrDefault\(') },
  @{ N='No splitt indexes remain';       Pass = ($p -notmatch 'splitt\[\d\]') },
  @{ N='LooksLikeDir defined';           Pass = (([regex]::Matches($p, 'private static bool LooksLikeDir')).Count -eq 1) },
  @{ N='LastField defined';              Pass = (([regex]::Matches($p, 'private static string LastField')).Count -eq 1) },
  @{ N='Deduplicates by TitleId';        Pass = ($p -match 'seen\.Contains\(info\.TitleId\)') },
  @{ N='No empty catch blocks';          Pass = ($p -notmatch '(?s)catch \(Exception ex\)\s*\{\s*\}') },
  @{ N='DownloadFile handles failures'; Pass = ($p -match 'Patch: do not throw on failure' -and $p -match 'return new byte\[0\];') },
  @{ N='DownloadFile timeout configured'; Pass = ($p -match 'request\.Timeout = 20000') },
  @{ N='Only one DownloadFile method'; Pass = (([regex]::Matches($p, 'private byte\[\] DownloadFile')).Count -eq 1) },
  @{ N='DownloadFile has retry loop';   Pass = ($p -match 'for \(int attempt = 0; attempt < 3; attempt\+\+\)') },
  @{ N='Skip reasons are visible';      Pass = ($p -match 'Patch: log skipped entries') },
  @{ N='LogLine method injected';       Pass = ($p -match 'Patch: scan logging' -and $p -match 'trophylog\.txt') },
  @{ N='Ctrl+M manual add injected';     Pass = ($p -match 'Patch: Ctrl\+M' -and $p -match 'AddGameFromFolder') },
  @{ N='GameFile used to locate four files'; Pass = ($p -match 'GameFile\.Find\(' -and $p -match 'Keys\.M') },
  @{ N='Panel switching injected';      Pass = ($p -match 'private void ShowPanel\(int which\)') },
  @{ N='At least 8 LogLine calls';       Pass = (([regex]::Matches($p, 'LogLine\(')).Count -ge 8) },
  @{ N='Log contains scan start';        Pass = ($p -match '=== Starting appmeta scan ===') },
  @{ N='Log contains success record';    Pass = ($p -match 'LogLine\("OK   "') },
  @{ N='TitleId uniqueness retained';    Pass = (([regex]::Matches($p, 'TitleIdUtil\.ForGameNpTitle')).Count -eq 1) },
  @{ N='Title defaults to original path'; Pass = ($p -match 'SfoUtil\.Enabled \? SfoUtil\.GetString') },
  @{ N='Title rewritten as UTF-8';       Pass = ($p -match 'SfoUtil\.SetString\(') },
  @{ N='CONTENT_ID validation inserted'; Pass = ($p -match 'Patch: CONTENT_ID validation' -and $p -match 'seg\[1\]\.Replace') },
  @{ N='pkg output check inserted';      Pass = ($p -match 'pkg not generated; orbis-pub-cmd may have failed') },
  @{ N='Filename remains unchanged';    Pass = ($p -match 'RemoveSpecialCharacters\(realTitle\)' -and $p -notmatch 'RemoveSpecialCharacters\(sfo\.Title\)') },
  @{ N='Hard-coded newpkgid removed';    Pass = ($p -notmatch '"XDPX30000_00"') },
  @{ N='Braces remain balanced';         Pass = ((([regex]::Matches($p,'\{')).Count) -eq (([regex]::Matches($p,'\}')).Count)) }
)
$fail = 0
foreach ($c in $checks) {
  if ($c.Pass) { Write-Host ("  [OK]   " + $c.N) -ForegroundColor Green }
  else { Write-Host ("  [FAIL] " + $c.N) -ForegroundColor Red; $fail++ }
}

Write-Host "`n=== Filename sanitization: CJK titles ===" -ForegroundColor Cyan
$names = @('The Last of Us Part II', '龍が如く 極', 'The Last of Us Part II', 'Game: Part 2 / Remaster?', '///', 'CON')
foreach ($n in $names) {
  $sb = New-Object System.Text.StringBuilder
  foreach ($ch in $n.ToCharArray()) {
    if ([char]::IsLetterOrDigit($ch) -or $ch -eq ' ' -or $ch -eq '-' -or $ch -eq '_' -or $ch -eq '.') { [void]$sb.Append($ch) }
    elseif ([char]::IsWhiteSpace($ch)) { [void]$sb.Append(' ') }
  }
  $out = $sb.ToString()
  if ($out -eq '') { $out = 'unlocker' }
  $reserved = @('CON','PRN','AUX','NUL','COM1','COM9','LPT1','LPT9')
  if ($reserved -contains $out.ToUpperInvariant()) { $out = '_' + $out }
  "  '{0}' -> '{1}'" -f $n, $out
}

Write-Host "`n=== Idempotence ===" -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-patch.ps1') -RepoPath $tmp | Out-Null
$p2 = Get-Content (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Raw
if ($p2 -eq $p) { Write-Host '  [OK]   Repeated execution makes no changes' -ForegroundColor Green }
else { Write-Host '  [FAIL] Repeated execution corrupted the file' -ForegroundColor Red; $fail++ }

Remove-Item $tmp -Recurse -Force
if ($fail -gt 0) { Write-Host "`n$fail checks failed" -ForegroundColor Red; exit 1 }
Write-Host "`nAll checks passed" -ForegroundColor Green
