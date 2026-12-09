# Changelog

This file is also the source of GitHub Release notes: when a `v*` tag is published, the workflow
uses the corresponding section as the Release body.

## [v1.0.8] - 2026-11-26

This release focuses on **connected unlocking**: a blue button on the main screen connects
directly to the PS4 GoldHEN FTP (port 2121) and writes custom unlock timestamps to trophies.
No PKG packaging, console clock adjustment, or access to the encrypted `trophy.img` is required.

### Connected unlocking
- The UI now has three columns: all trophy sets found over FTP (name + progress) on the left,
  trophy details in the middle, and time editing on the right.
- Enter local date and time manually (automatically converted to UTC when written), or import a
  CSV (`ID,YYYY-MM-DD HH:mm:ss`; the header row is skipped automatically).
- Added a "Do not overwrite time for already unlocked trophies" option, **enabled by default**:
  trophies already unlocked on the console keep their existing timestamps.
  The option is honored when applying to a single trophy, importing a CSV, and writing; the
  console's actual state at the time of writing is used. Already-unlocked rows are highlighted
  light blue. Uncheck the option to change their timestamps.
- Platinum trophies are skipped by default (the system awards them automatically after all other
  trophies are earned); check the option to force a write.

### Safety boundaries
- Only `unlocked` / the two timestamp fields in `tbl_trophy_flag` and progress statistics in
  `tbl_trophy_title` are modified. **Revision / game name / identity digest are never touched**
  (testing showed that changing them causes the service to reject the data and rebuild the
  entire database with progress set to 0).
- Before writing, the database is backed up on the console to
  `/data/trophy_bak/trophy_local_<NPWR>_<timestamp>.db`. Backups no longer accumulate as `.bak`
  files in the trophy database directory; delete the whole backup directory later to roll back.
- Before writing, checks that `data/<NPWR>/trophy.img` exists; writing is refused for games whose
  trophy data has not been initialized.
- Global exception handling: unhandled exceptions are written to `%TEMP%\pkgstudio-crash.log`
  and shown in a dialog instead of silently crashing.

### ⚠ A full reboot is required after writing
After writing the database, **fully restart the PS4 (shut down and power on; do not use Rest Mode)**.
Before restarting, **do not launch the game or open the trophy application**.
Launching the game rebuilds trophy data from the old state in `trophy.img`, clearing the new
unlock state back to 0. Testing: after writing, entering the game to view trophies reset progress
to 0% within 67 seconds; the same write followed by a full reboot consistently preserved 100%.

### Fixes
- Fixed the crash when clicking "Connect and Read" in v1.0.7: SQLite now opens using a direct
  Windows path (the previous `file:C:/...` lacked `///`, was treated as a relative path, and
  failed to open; the exception was uncaught in the UI callback and crashed the process). Added
  try-catch to that callback.

### On-demand reading of large packages (PKG import)
- PKG import now **parses only the header / entry table and reads the small entries it needs**
  (`param.sfo` / `nptitle` / `npbind` / `icon0` / `trophyNN`). It no longer makes upstream
  `Read_PKG` allocate `new byte[size]` for every entry, keeping game content that may be tens of
  GB out of memory and avoiding failures to read later entries caused by 32-bit entry offsets.
- Encrypted entries continue using the original key3 decryption (RSA key seed + AES-CBC), but
  only target entries are processed. Unsupported encryption types or malformed packages fall
  back to the original full read.
- Added a diagnostic entry point: `PkgStudio.exe --probe <pkg path> <output file>` runs the read
  without opening the UI and writes out the results for large-package verification.
- Tested on CUSA34390 (GoW Ragnarök, 96,191,381,504 bytes / about 89.6 GiB): on-demand read took
  81 ms and retrieved param 6336B, nptitle 160B, npbind 532B, and trophy 3.7MB, with no fallback
  and no full-package extraction.

### Trophy files no longer have to be named trophy00
PKG imports no longer require a trophy file named `trophy00.trp`. Testing showed that
*PROTOTYPE BIOHAZARD* (CUSA06545) contains only `trophy01.trp` / `trophy02.trp`; the Devil May Cry
collection, Uncharted Legacy, and others also contain multiple TRPs. The old version recognized
only `trophy00`, marked these packages incomplete, discarded the already-read param/nptitle/npbind,
and then failed during Orbis extraction.
The importer now matches any number using the `TROPHY__TROPHY<number>_TRP` prefix and collects all
TRPs, using the lowest-numbered one as the main TRP. `trophy*.trp` is also used as a wildcard in
the extraction path. TRP is now optional: when a package has none, it automatically uses
no-trophy-trp (registering from the existing definitions in `/user/trophy/conf/` on the console),
as with collection packages.

## [v1.0.6] - 2026-11-21

Added a **trophy grade** column to the right of the trophy list: Platinum / Gold / Silver / Bronze,
with a different color for each grade.
The grade comes from `OrbisNpTrophyDetails.Unk00` (the OpenOrbis headers do not name this field;
its values match `tbl_trophy_flag.grade` in the trophy database: 1 Platinum, 2 Gold, 3 Silver,
4 Bronze). At startup, the raw values of `Unk00 / Unk01` for the first 8 trophies are written to
`/data/trophy_unlocker.log` to help verify the field offsets.

Also relaxed the restriction on trophy 0: **it is only blocked from individual unlocking and
moved to the end of one-click unlock when confirmed as Platinum (grade = 1)**. Games without a
Platinum trophy, and cases where the **grade cannot be read** (usually hidden trophies, whose
grade is not exposed before unlocking; hidden trophies cannot be Platinum), are treated as regular
trophies. They can be unlocked directly with X and are included in the normal one-click unlock
order. A clear message is shown if the system still rejects a Platinum unlock (`0x8055160d`).

## [v1.0.5] - 2026-11-20

Added a **trophy description** below each trophy name in the unlocker UI. The data comes from
`TrophyDetails` in `sceNpTrophyGetTrophyInfo`; line breaks are collapsed to spaces, and text is
truncated at UTF-8 character boundaries to fit on one line.
Unlocked names are white and descriptions bright green; locked names and descriptions are dark
gray, making their states easy to distinguish.
Row height increased from 56 to 68, and the page size changed from 14 to 11 entries to keep the
status bar visible.

## [v1.0.4] - 2026-11-16

Polished the UI and packaging: package names no longer lose non-English text, icons can be fetched
from the console, and the default output directory is beside the exe.

### Added

- **Preserve non-English characters in package names**: the old filename allowlist only kept
  `A-Z 0-9 space - _`, stripping non-English titles and leaving names such as `_XDPXxxxx.pkg`.
  Now only Windows-invalid `\ / : * ? " < > |` characters are replaced with their corresponding
  full-width forms; other characters, including Japanese text and `™`, are retained.
- **FTP icons**: when packaging, searches for cover art in order at
  `/user/appmeta/<TID>/icon0.png` → `/user/appmeta/external/<TID>/icon0.png` →
  `/mnt/ext0|ext1|usb0|usb1/user/appmeta[/external]/<TID>/icon0.png`, then uses it as the
  unlocker icon background (`appmeta` contains only `npbind/nptitle`; the previous source could
  never provide an icon). Disc versions, games never launched, or deleted base games still fall
  back to the template icon.
- **Default output directory `<exe directory>\PKG`**, created when the program starts; the input
  field supports relative paths (resolved from the exe directory).

### Changed

- **Reworked the top toolbar**: split into two rows of regular controls; buttons now have borders
  and hover feedback (previously a single ToolStrip pushed controls into its overflow menu when
  the window was narrow). `...` is now "Browse...", and the output path is directly editable with
  changes taking effect immediately.
- **Fixed template path** to `template/` beside the exe; manual entry is no longer offered.
  Relative paths now follow the app when it is moved to another machine.
- **Release package is now complete**: template files such as `orbis-pub-cmd.exe` and
  `CONTENTS.zip` are included, so packaging is possible immediately after extraction without
  finding them in the upstream repository.

## [v1.0.3] - 2026-11-12

Collection games (multiple trophy sets under one Title ID) now work correctly. Also fixed
undisplayed UI symbols.

### Added

- **Choose a trophy set in collection games**: reads each NPCOMMID and its service label from
  `npbind.dat` during packaging and includes it as `/app0/games.csv`; the unlocker uses it to
  choose which trophy set to register instead of hard-coding `label=0`.
- **Switch with `□` in the UI**: opens the "Select Trophy Set" panel; use ↑↓ to select and X to
  confirm. The context is registered again, trophies are recounted, and the list is refreshed.
  The list header shows "N trophy sets in this package, current i/N: NPWRxxxxx_00".
- If `games.csv` cannot be read, falls back to `npbind.dat`; if neither is readable, probes
  service labels at startup and writes the actual `open` error code to
  `/data/trophy_unlocker.log`.

### Fixes

- **`CreateContext 0x80551613`: each trophy set could be entered only once; switching back always failed**.
  The PS4 allows only one context per service label. The old implementation created a new pair
  every time and was rejected on switching back. Each trophy set now stores its `ctx/hdl` after
  successful registration and reuses them when returning (logged as `reuse game` / `reuse label`).
- **Collection packages failed at startup (e.g. Naruto trilogy CUSA06133)**: "3 commids + a TRP
  containing only the first commid" caused the system to fail during startup before it could even
  write a log. Packages with multiple commids in `npbind` now always omit `trophy00.trp`; each
  set uses its existing definition from `/user/trophy/conf/` on the console (as with the
  consistently working CUSA01399). Single-commid behavior is unchanged.
- **UI `↑ ↓ → ○ △ □` did not display**: v1.0.2 lost the entire symbol range while converting the
  font from OTF to TTF. Restored 19 arrow/geometric glyphs from the old font and verified that
  outline symbols (`○ □ △ ◇ ☆`) remained unfilled.

### Notes

- **Repackage with this release**: the unlocker is bundled in the package, so packages made with
  v1.0.2 and earlier do not include the new logic.
- Only trophy sets with existing definitions on the console (`/user/trophy/conf/<NPWR>`) can be
  selected. If a game has never been launched, switching to it may fail to register; launch the
  game once on the console first.
- The public package omits proprietary Sony files (`orbis-pub-cmd.exe` / `CONTENTS.zip`, etc.);
  before packaging for the first time, add them as described in `template/README.txt`.

## [v1.0.2] - 2026-11-10

- Use the verified, packageable `param.sfo` from the template's `CONTENTS.zip` as the base, only
  replacing TITLE_ID / CONTENT_ID / display name. Fixes `img_create` reporting
  `unexpected Application Version (APP_VER)` for patched games (whose appmeta contains the
  patch-version SFO).
- Also removes the risk caused by the `HP9000-` prefix in patch CONTENT_IDs.

## [v1.0.1] - 2026-11-10

- Allow FTP scanning of `CATEGORY=gp` (patched game base packages) instead of silently discarding
  them as patch packages.
- Add external-drive path `system_data/priv/appmeta/external/` to the scan, restoring the game
  list from only a handful of entries to about 180.
- Change the UI font to TTF (this conversion lost the symbol range; restored in v1.0.3).

## [v1.0.0] - 2026-11-06

First release: scan games on the console over FTP → select a game → create a PKG with a trophy
unlocker.
