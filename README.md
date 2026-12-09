# PS4 Trophy Pkg Studio

### This is a fork of [PS4 Trophy Pkg Studio](https://github.com/xxxMKPxxx/ps4-trophy-pkg-studio) with its source code translated to English.


A Windows graphical tool for creating PS4 game PKGs with a trophy unlocker. Unlocking is
performed through the system trophy manager (`sceNpTrophyUnlockTrophy`), with real timestamps
and completion percentages. It supports unlock-order files (to control pacing by seconds),
an English interface, icon composition, and automatic handling of games with multiple DLC trophy groups.

> ⚠️ **Warning**: This only affects local data. Once trophies are synced with PSN, the change
> cannot be undone. We recommend disconnecting from the network and backing up
> `/user/home/<uid>/trophy/` first. This project is for learning and research; use it at your own risk.

## `pkg-studio/` — Main tool (recommended)

A standalone WinForms application.

- Left-hand table: **drag and drop** game `pkg` files (multiple selection supported), or click
  "Import PKG"; the tool automatically extracts the package and reads `param.sfo`.
- Categorizes by `CATEGORY`: `gd` = game (can be packaged), `gp` = update, `ac` = DLC.
  The latter two are marked in red and labeled "Unavailable" because trophy packages can only be
  generated from the base game.
- The default output directory is the **`PKG` folder beside the exe** (created at startup);
  click "Browse..." to change it. The template is fixed at `template/` beside the exe and cannot
  be changed manually, so it remains valid when moving the app or using another machine.
- "Scan FTP" lists PS4 games in the same table
  (including both `CUS*` games and legacy `XDPX*` unlockers — **legacy unlockers can be used
  directly as extraction sources to create new packages**, even if the original game PKG has
  been deleted and need not be downloaded again).
- Generated pkg filenames preserve non-English characters (only Windows-invalid
  `\ / : * ? " < > |` are replaced by their full-width equivalents, without losing information).
- Packaging only performs **equal-length in-place replacements** (`TITLE_ID` is 9 characters,
  as is the corresponding segment of `CONTENT_ID`); it does not rebuild the `param.sfo` structure.
  Rewriting it wholesale can make the PS4 reject the package (CE-34629).
- **Protection for multiple DLC trophy groups**: automatically counts trophy groups in the TRP
  (`GRxxx.PNG` icons). Single-group games package `trophy00.trp` normally; multi-group games omit
  the TRP, and the unlocker registers with the trophy sets already created on the console
  (the game must have been launched on the console once). Including a TRP for a multi-group game
  can create an "empty record" in the console trophy database and cause NP-32339-0 for all trophy operations.
- Name an order file `trophy_order_<TITLE_ID>.csv` and place it in the output directory to include it in the package.

Build: `.github/workflows/studio.yml` compiles on `windows-latest` and copies the upstream
`TrophyUnlocker/Resources` `.gp4` project, `orbis-pub-cmd.exe`, `CONTENTS.zip`,
`icon1.png`, and other files into `template/` in the artifact directory.
**The published zip is complete**: extract it and start packaging without sourcing Sony template files yourself.
These files come from `TrophyUnlocker/Resources` in upstream
[PS4_Tools](https://github.com/xXxTheDarkprogramerxXx/PS4_Tools); they are not included in this repository's source.
Download `PkgStudio-v*.zip` from Releases to get started.

## `unlocker-app/` — Unlocker application (C, bundled in the PKG)

A standalone PKG application built with the OpenOrbis toolchain: `VideoOut` renders the screen,
`Pad` reads the controller, `FreeType` renders text, and it links the official
`libSceNpTrophy` stub. The build produces an SCE ELF (`create-fself -out=`), which is placed in
the PKG as `eboot.bin`.

Each trophy row displays a **name and description** (the description comes from
`OrbisNpTrophyDetails.TrophyDetails` in `sceNpTrophyGetTrophyInfo`; line breaks are collapsed to
spaces and text is truncated at UTF-8 character boundaries). A separate column shows the
**trophy grade** (Platinum / Gold / Silver / Bronze), with colors by grade.
Unlocked names are white and descriptions green; locked names and descriptions are dark gray.
There are 11 entries per screen; long descriptions are truncated to fit.

Grades come from `OrbisNpTrophyDetails.Unk00` (the OpenOrbis headers do not name this field;
its values match `tbl_trophy_flag.grade` in the trophy database: 1 Platinum / 2 Gold / 3 Silver /
4 Bronze). At startup, the raw `Unk00 / Unk01` values for the first 8 trophies are written to the
runtime log for verification.

**Trophy 0**: it is only prevented from being unlocked individually and moved to the end of
one-click unlock when it is **confirmed** to be Platinum (grade = 1).
Games without a Platinum trophy, and cases where the **grade cannot be read**, treat it as a
regular trophy that can be unlocked with X and placed in its normal one-click unlock order.
Hidden trophies usually do not expose their grade before unlocking, and hidden trophies cannot be Platinum.

In-game controls:

| Button | Action |
|---|---|
| ↑ / ↓ | Move cursor |
| L2 / R2 | Page up/down |
| `X` | Unlock the selected trophy |
| `L1 + ○` | Unlock all (one at a time in order-file order; shows the **current trophy ID**, name, progress bar, and real-time countdown in seconds; press again while running to stop) |
| `△` | Refresh unlock status |
| `□` | Switch trophy set (collection games with multiple NPCOMMIDs in the package only) |
| `○` | **No longer exits the program**; pressing it alone shows a message, while the completion screen still lets you return to the list |

> **Close the application**: press **PS button → Close Application**. When a PS4 big app
> returns from `main` by itself, the kernel treats it as an abnormal termination (CE-34878-0).
> The UI therefore stays resident and the program never returns on its own; only startup failures
> call `sceSystemServiceKillApp(appid, -1, 0, 0)` to close without generating a crash report.

### Unlock order file

In PkgStudio, right-click a game → "Unlock Order", edit the file, then generate the PKG. The file
is included at `/app0/trophy_order.csv`. Use one entry per line (**delay is in seconds**):

```
1,2      # Trophy ID, delay in seconds
2,2
0,5      # Trophy 0 is usually Platinum; put it last (the system may award it automatically after all others are earned, so it can be omitted)
```

- **File absent**: unlock by trophy ID, one at a time, with a default 1-second interval; Platinum trophy 0 is automatically moved to the end.
- **File present**: unlock in file order, waiting the specified **number of seconds** after each one; already unlocked trophies are skipped.
  If no delay is specified, the default is 1 second; the maximum is 600 seconds. Timing uses the system monotonic clock, so 1 second is a real second.
- **Interrupted**: on the next launch, already unlocked trophies are skipped; unlocking starts immediately from the first locked trophy, then continues with the specified delays.
- The UI font `font.ttf` is included in the PKG so non-English trophy names display correctly.

### Collection games (multiple trophy sets in one package)

Collection games such as *Uncharted: The Nathan Drake Collection* (CUSA01399) have multiple
independent `NPCOMMID`s in `npbind.dat` rather than one (`NPWR09798_00` / `NPWR09799_00` /
`NPWR09801_00` for this title). Each block is 384 bytes; `+16` in the block is the
**NP Service Label** (an ASCII digit). This is the third argument to `sceNpTrophyCreateContext`.
Hard-coding it to `0` causes collections with labels `1/2/3` to consistently return
`0x80551626` (a nonexistent label was requested).

`npbind.dat` is a protected system file: gp4 places it in `sce_sys/` where the system trophy
service can read it, but a big app cannot open `/app0/sce_sys/npbind.dat` at runtime. PkgStudio
therefore writes the parsed result to `/app0/games.csv` in the root of app0 during packaging
(one `label,label_ascii,NPCOMMID` entry per line). The unlocker reads it and registers the first
game by default. If the manifest cannot be read, startup probes labels `0..5` and their
corresponding ASCII values as a fallback, and logs the actual `open` error code.

**Packaging rule**: when `npbind` contains multiple `NPCOMMID`s, `trophy00.trp` is automatically
**omitted**. The console has only one `TROPHY.TRP` (taken from the first commid); including it in
the package would only cover the first trophy set, leaving the other commids undefined. Testing
showed this can prevent the application from reaching `main` (as with the Naruto trilogy,
CUSA06133). Without the TRP, all three trophy sets use their respective definitions on the
console in `/user/trophy/conf/`, as verified with CUSA01399.

Press `□` to open the "Select Trophy Set" panel; use ↑/↓ to select and X to confirm. The context
is switched, trophies are recounted, and the list is refreshed.
Each trophy set's context is created and registered only the **first** time it is selected;
subsequent switches reuse that pair of handles. The PS4 allows only one context per NP Service
Label; repeating `CreateContext` returns `0x80551613` (testing showed switching 1→2→3 and then
back to 1 fails). For this reason, all trophy sets are not registered at startup, avoiding empty
records in the trophy database. The top of the list shows the current set number and its NPCOMMID.

> If a game corresponding to a trophy set has never been launched on the console, the set may not
> yet exist in the system trophy database, and switching to it can fail during registration.
> Launch that game on the console once, then try again.

**UI font**: `unlocker-app/assets/font.ttf` is the Source Han Sans SC TTF version.
The OTF-to-TTF conversion originally dropped the arrows and geometric symbols; the outlines for
glyphs such as `↑ ↓ → ○ △ □` have since been converted back into glyf and restored, so the UI
button hints display correctly.

### PKG display name and icon

- **Display name**: `Trophy: <game name>`. The base is the verified, packageable `param.sfo` from
  the template's `CONTENTS.zip` (`APP_VER=01.00` / `CATEGORY=gd`); only equal-length
  `TITLE_ID` / `CONTENT_ID` replacements and a `TITLE` write are made. The SFO table structure is
  not rebuilt (avoids CE-34629). This also prevents `img_create` from rejecting games with
  installed patches (`APP_VER` in the patch SFO is not `01.00`) with
  `unexpected Application Version`. If the title exceeds the available space, it is truncated at
  a UTF-8 character boundary, never splitting a character.
- **Icon**: the game's own `icon0.png` is used as the background, with a transparent trophy icon
  (`template/icon1.png`) overlaid in the center. The output is a 512×512 PNG without alpha.
  For local PKGs, `ICON0_PNG` is read from the package entry table. For FTP imports, packaging
  searches `/user/appmeta/<TITLE_ID>/icon0.png`,
  `/user/appmeta/external/<TITLE_ID>/icon0.png`, then
  `/mnt/ext0|ext1|usb0|usb1/user/appmeta[/external]/<TITLE_ID>/icon0.png`
  (the `appmeta` directory only contains `npbind/nptitle`, not icons). If none is found (disc
  version / never launched), the template icon is used instead.

## `trophy-unlocker-patch/` — Patch for the upstream TrophyUnlocker (legacy approach)

The original tool hard-coded `newpkgid` to `XDPX30000_00`, causing all Unlockers to share a Title
ID; installing a second one replaced the first. The patch derives a unique `XDPX#####` from the
game's Title ID so multiple packages can coexist.

```bat
git clone https://github.com/xXxTheDarkprogramerxXx/PS4_Tools.git
cd PS4_Tools
build.bat  D:\PS4_Tools
```

You can also build directly on GitHub: the `build windows tool` workflow clones the upstream
repository on `windows-latest`, applies the patch, builds with MSBuild, and publishes the
**TrophyUnlocker** artifact (the entire `bin\Release` directory, including runtime DLL dependencies).

Patch highlights:

1. **Unique Title ID** — derives `XDPX#####` for each game so multiple Unlockers can coexist.
2. **Preserve non-English filenames** — the original allowed only `0-9A-Za-z`, stripping CJK titles to an empty name and producing `\.pkg`.
3. **Fix csproj references** — upstream source is incomplete (missing `PS4_Tools.csproj`; the `PARAM.SFO` `HintPath` is an absolute path on the author's machine). `apply-patch.ps1 -ReferenceDir` instead points to the prebuilt DLLs in `TrophyUnlocker\bin\Release`.
4. **FTP port 1337 → 2121**; expand scanned directories to all `appmeta` locations and add detailed logs.
5. **Rewrite SFO titles as UTF-8** (`SfoUtil.cs`) — disabled by default (testing showed rewriting makes the PS4 reject packages with CE-34629).

## Directory structure

| Directory | Contents |
|---|---|
| `pkg-studio/` | Main tool (WinForms / C#) |
| `unlocker-app/` | Unlocker application (C, OpenOrbis toolchain, distributed in the PKG) |
| `trophy-unlocker-patch/` | Patch for upstream PS4_Tools TrophyUnlocker (legacy approach) |
| `ps4-trophy-plugin/` | Early GoldHEN plugin approach (deprecated; source retained only) |

## Acknowledgments and references

This project builds on the following excellent projects and research; our thanks to the original authors:

- **[PS4_Tools](https://github.com/xXxTheDarkprogramerxXx)**
  by [xXxTheDarkprogramerxXx](https://github.com/xXxTheDarkprogramerxXx)
  — the target of the `trophy-unlocker-patch` (TrophyUnlocker comes from this project);
  `TrophyUnlocker/Resources` (`CONTENTS.zip`, the `.gp4` project, `orbis-pub-cmd.exe`) supplies
  this tool's packaging template and is included in the complete Release package, but not in the repository source.
- **[OpenOrbis PS4 Toolchain](https://github.com/OpenOrbis/OpenOrbis-PS4-Toolchain)**
  — build toolchain for `unlocker-app` (clang/lld cross-compilation, `create-fself` for SCE ELF
  generation, and the official stub linking method).
- **[GoldHEN](https://github.com/alfhen/GoldHEN)** (SiSTRo and project contributors)
  — provides built-in FTP (port 2121) and the fPKG installation/runtime environment.
- **PS4 homebrew community** — public research on SCE ELF / SELF formats, `libSceNpTrophy`,
  `param.sfo` structure, trophy data storage layout, and related topics underpins all key
  decisions in this project.
- **[Source Han Sans](https://github.com/adobe-fonts/source-han-sans)**
  (developed jointly by Adobe and Google under the SIL Open Font License 1.1) — the font used
  in the unlocker UI (`unlocker-app/assets/font.ttf` contains SC Bold, rendered by FreeType).
  Supports both Simplified and Traditional Chinese and can be freely redistributed.

## License

MIT; see [LICENSE](LICENSE). Components quoted or derived from upstream projects follow their
original licenses. Sony SDK tools such as `orbis-pub-cmd` are included only in the complete
Release package and are not part of this repository's source.
