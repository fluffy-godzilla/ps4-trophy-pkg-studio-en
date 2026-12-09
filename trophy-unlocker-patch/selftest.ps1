# Verify apply-patch.ps1: Title ID + filename sanitization
$ErrorActionPreference = 'Stop'
$tmp = Join-Path $env:TEMP ("tup-test-" + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path (Join-Path $tmp 'TrophyUnlocker') -Force | Out-Null

# Use the actual Form1.cs structure, including the original RemoveSpecialCharacters method and surrounding code.
$form = @'
using System;
using System.Text;
namespace TrophyUnlocker
{
    public partial class Form1 : Form
    {
        private void backgroundWorker2_DoWork(object sender, DoWorkEventArgs e)
        {
            string tmpcontentid = "EP2165-XDPX30000_00-TROPHYUNLOCKXXXX";
            string newpkgid = "XDPX30000_00";

            var sfo = new Param_SFO.PARAM_SFO(AppCommonPath() + @"CONTENTS\sce_sys\param.sfo");
            byte[] newtit = Encoding.UTF8.GetBytes(newpkgid);

            UpdateProgress("Renaming PKG");
            if (File.Exists(saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg"))
            {
                File.Delete(saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg");
            }
            File.Move(saveFileDialog1.SelectedPath + @"\" + sfo.ContentID + "-A" + sfo.APP_VER.Replace(".", "") + "-V" + version.Replace(".", "") + ".pkg",
                      saveFileDialog1.SelectedPath + @"\" + RemoveSpecialCharacters(sfo.Title) + ".pkg");
        }

        public static string RemoveSpecialCharacters(string str)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in str)
            {
                if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '.' || c == '_' || c == ' ')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }
    }
}
'@

$csproj = @'
<Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <ItemGroup>
    <Compile Include="Form1.cs">
      <SubType>Form</SubType>
    </Compile>
  </ItemGroup>
</Project>
'@

Set-Content -Path (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Value $form -Encoding UTF8
Set-Content -Path (Join-Path $tmp 'TrophyUnlocker\TrophyUnlocker.csproj') -Value $csproj -Encoding UTF8

Write-Host "Temporary repository: $tmp" -ForegroundColor DarkGray

& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-patch.ps1') -RepoPath $tmp
if ($LASTEXITCODE -ne 0) { throw "First run failed, exit=$LASTEXITCODE" }

$patched = Get-Content (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Raw

Write-Host "`n=== Structural checks ===" -ForegroundColor Cyan
$open  = ([regex]::Matches($patched, '\{')).Count
$close = ([regex]::Matches($patched, '\}')).Count
$defs  = ([regex]::Matches($patched, 'public static string RemoveSpecialCharacters')).Count

$checks = @(
    @{ Name = 'Hard-coded Title ID removed'; Pass = ($patched -notmatch 'newpkgid\s*=\s*"XDPX30000_00"') },
    @{ Name = 'Declaration retained';         Pass = ($patched -match 'string newpkgid;') },
    @{ Name = 'Assignment follows sfo';        Pass = ($patched -match 'var sfo = new Param_SFO\.PARAM_SFO[^\r\n]*\r?\n\s*newpkgid = TitleIdUtil\.ForGameNpTitle\(sfo\.TitleID\);') },
    @{ Name = 'Utility class copied';          Pass = (Test-Path (Join-Path $tmp 'TrophyUnlocker\TitleIdUtil.cs')) },
    @{ Name = 'Utility class added to csproj'; Pass = ((Get-Content (Join-Path $tmp 'TrophyUnlocker\TrophyUnlocker.csproj') -Raw) -match 'TitleIdUtil\.cs') },
    @{ Name = '.bak file created';             Pass = (Test-Path (Join-Path $tmp 'TrophyUnlocker\Form1.cs.bak')) },
    @{ Name = 'Old filename logic removed';    Pass = ($patched -notmatch "c >= '0' && c <= '9'") },
    @{ Name = 'New filename logic applied';    Pass = ($patched -match 'char\.IsLetterOrDigit') },
    @{ Name = 'Method has a single definition';Pass = ($defs -eq 1) },
    @{ Name = 'Braces remain balanced';         Pass = ($open -eq $close) },
    @{ Name = 'Calls after method retained';    Pass = ($patched -match 'Renaming PKG' -and $patched -match 'File\.Move') }
)

$fail = 0
foreach ($c in $checks) {
    if ($c.Pass) { Write-Host ("  [OK]   " + $c.Name) -ForegroundColor Green }
    else         { Write-Host ("  [FAIL] " + $c.Name) -ForegroundColor Red; $fail++ }
}

Write-Host "`n=== Sanitization equivalence (PowerShell implementation of the same algorithm) ===" -ForegroundColor Cyan
function Sanitize([string]$str) {
    if ([string]::IsNullOrEmpty($str)) { return 'unlocker' }
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $str.ToCharArray()) {
        if ([char]::IsLetterOrDigit($ch) -or $ch -eq ' ' -or $ch -eq '-' -or $ch -eq '_' -or $ch -eq '.') { [void]$sb.Append($ch) }
        elseif ([char]::IsWhiteSpace($ch)) { [void]$sb.Append(' ') }
    }
    $s = $sb.ToString().Trim().TrimEnd('.')
    if ($s.Length -eq 0) { $s = 'unlocker' }
    if ($s.Length -gt 100) { $s = $s.Substring(0, 100).TrimEnd('.', ' ') }
    return $s
}
$cases = @(
    @{ In = '龍が如く 極';             Want = '龍が如く 極' },
    @{ In = 'The Last of Us Part II'; Want = 'The Last of Us Part II' },
    @{ In = 'The Last of Us Part II';  Want = 'The Last of Us Part II' },
    @{ In = 'Game: Part 2 / Remaster?'; Want = 'Game Part 2  Remaster' },
    @{ In = '///';                     Want = 'unlocker' },
    @{ In = '';                        Want = 'unlocker' }
)
foreach ($c in $cases) {
    $got = Sanitize $c.In
    if ($got -eq $c.Want) { Write-Host ("  [OK]   '{0}' -> '{1}'" -f $c.In, $got) -ForegroundColor Green }
    else { Write-Host ("  [FAIL] '{0}' -> '{1}'  (expected '{2}')" -f $c.In, $got, $c.Want) -ForegroundColor Red; $fail++ }
}

Write-Host "`n=== Idempotence ===" -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-patch.ps1') -RepoPath $tmp
$after = Get-Content (Join-Path $tmp 'TrophyUnlocker\Form1.cs') -Raw
if ($after -eq $patched) { Write-Host '  [OK]   Repeated execution makes no further changes' -ForegroundColor Green }
else { Write-Host '  [FAIL] Repeated execution corrupted the file' -ForegroundColor Red; $fail++ }

Write-Host "`n=== Patched method (first 12 lines) ===" -ForegroundColor Cyan
$m = [regex]::Match($patched, 'public static string RemoveSpecialCharacters[\s\S]*?\n        \}')
($m.Value -split "`n") | Select-Object -First 12 | ForEach-Object { "  " + $_.TrimEnd() }

Remove-Item $tmp -Recurse -Force
if ($fail -gt 0) { Write-Host "`n$fail checks failed" -ForegroundColor Red; exit 1 }
Write-Host "`nAll checks passed" -ForegroundColor Green
