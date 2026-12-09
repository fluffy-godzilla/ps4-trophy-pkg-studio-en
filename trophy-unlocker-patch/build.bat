@echo off
chcp 65001 >nul
REM ============================================================
REM  Build the patched TrophyUnlocker.exe in one step
REM
REM  Usage:  build.bat  D:\PS4_Tools
REM  Requires: Visual Studio 2019/2022 Build Tools (MSBuild)
REM          If missing, install the free VS Build Tools:
REM          https://visualstudio.microsoft.com/visual-cpp-build-tools/
REM ============================================================
setlocal enabledelayedexpansion

if "%~1"=="" (
    echo Usage: build.bat ^<PS4_Tools repository path^>
    echo Example: build.bat D:\PS4_Tools
    exit /b 1
)

set "REPO=%~1"
set "CSPROJ=%REPO%\TrophyUnlocker\TrophyUnlocker.csproj"

if not exist "%CSPROJ%" (
    echo [!] Not found: %CSPROJ%
    exit /b 1
)

echo [*] Applying patch...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0apply-patch.ps1" -RepoPath "%REPO%"
if errorlevel 1 (
    echo [!] Patch failed
    exit /b 1
)

echo.
echo [*] Finding MSBuild...
set "MSBUILD="
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"

if exist "%VSWHERE%" (
    for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe`) do (
        set "MSBUILD=%%i"
    )
)

if not defined MSBUILD (
    if exist "%ProgramFiles%\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" (
        set "MSBUILD=%ProgramFiles%\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
    )
)

if not defined MSBUILD (
    echo [!] MSBuild not found. Install VS Build Tools and try again.
    echo     You can also open this directly in Visual Studio:
    echo     %CSPROJ%
    exit /b 1
)

echo [+] MSBuild: !MSBUILD!
echo.
echo [*] Building (Release / Any CPU)...
"!MSBUILD!" "%CSPROJ%" /t:Restore,Build /p:Configuration=Release /p:Platform="Any CPU" /v:minimal /nologo
if errorlevel 1 (
    echo.
    echo [!] Build failed. Common causes: missing NuGet packages or .NET Framework 4.x targeting pack in Visual Studio.
    exit /b 1
)

echo.
for /r "%REPO%\TrophyUnlocker" %%f in (TrophyUnlocker.exe) do (
    echo [+] Artifact: %%f
)

echo.
echo Done. The generated exe assigns a unique Title ID (XDPX#####) to each game;
echo multiple Unlockers can coexist without replacing one another.
endlocal
