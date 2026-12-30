# Changelog

All notable changes to FieldKit are recorded here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
this project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.2.1] - 2026-12-30

### Fixed

- Clear temporary files checks and deletes each file or folder as one open item, not by its path. A temp folder that is a link to another place is left alone, and the result says so. So is a folder that belongs to another account. Preview no longer counts files and folders that are in use.
- Clear temporary files finishes when a folder's name is only dots and spaces, and leaves a folder whole when a program is working in it.
- `PC-Maintenance.ps1` clears loose temporary files older than 24 hours and leaves folders alone. It no longer follows the `TEMP` and `TMP` settings to another folder. If you run it on a schedule, replace your copy. On a computer with several accounts, the old version could be used by another account to empty a folder of its choice. The guide's commands changed too.
- `PC-Maintenance.ps1` runs on Windows PowerShell 5.1, the version that comes with Windows. Long dashes in its text stopped it from starting there; it ran only on PowerShell 7.
- `PC-Maintenance.ps1` no longer reports an error when Windows is up to date.

## [2.2.0] - 2026-12-28

### Fixed

- FieldKit could crash on exit after a long session. Its native DLLs were unpacked to `%TEMP%\.net\FieldKit`, and Storage Sense or another temp cleaner could delete one before FieldKit loaded it. A release now restarts itself once at launch so the DLLs unpack to `C:\FieldKit\.runtime`, which only administrators can change. There is no second elevation prompt. Older 2.2 unpack folders in `C:\FieldKit\.runtime` are removed at startup when no running program holds them. Folders left in `%TEMP%\.net\FieldKit` by 2.1 and earlier are not touched: an elevated delete there could be redirected by a junction, and Clear temporary files leaves `.net` alone too.
- Clear temporary files leaves `%TEMP%\.net` alone, and no longer deletes part of a folder: a folder is removed only when nothing holds any file in it.
- The session log now records the version, elevation, account, kit folder and where the runtime files came from, then one line per update job with the path of its log. It ends with "FieldKit closed normally", so a log without that line marks a crash or forced close. Before, a session that only ran updates left an empty log.
- Apps installed for one account only (winget code 0x8A15007D) are now updated as the signed-in user without administrator rights, through a one-off scheduled task that is deleted afterwards. Its output comes back over a named pipe, so the elevated FieldKit never reads or deletes files in a folder the account can change. This works when FieldKit runs as the account signed in at the desktop.
- winget code 0x8A15008E now says to uninstall the app and install the new version, instead of showing the raw code.
- A failed installer's exit code is shown in the result.
- An app update that fails twice for the same version is marked "Needs manual install". Update all leaves it out; ticking it runs it again. A failure that depends on the moment (the app was running, the run was stopped) is not counted.
- A portable app whose exe is running (winget prints only "Access is denied.") now says to close the app, instead of "winget returned 0x00000001".
- Run summaries log only failed rows as ERROR. The rest of the summary is INFO.
- App names no longer carry the old version ("LM Studio 0.4.28+2: Updated"), and successful updates show the version change.
- A version winget can only bound ("< 8.0.0") shows as "unknown (older than 8.0.0)".
- The results of an update run list each update the check found that was not selected.
- Run asks before it empties the Recycle Bin, which cannot be undone. Preview does not ask.
- Clear temporary files is marked "Check" and says how many old folders it left when other accounts may be able to write to them. Before, it said "Done" even when most of the old folders were still there.
- PC health shows good results in green, things to look at in amber, and missing antivirus protection or a failing disk in red. Before, all of them were the same grey.

### Changed

- Install apps is one list grouped by what each app is for. Each row shows whether it is an essential, a technician tool or one of Keith's picks. **Select essentials** and **Select technician tools** tick those sets. Apps installed from the vendor's site are listed together at the end. The collapsible Keith's picks section is gone, and filtering or collapsing no longer clears ticks.

## [2.1.0] - 2026-11-18

- Install apps separates the four main choices, technician tools and optional picks. Arq's official installer is available under Keith's picks.
- Tools & repair adds PC health and read-only startup comparisons. Settings groups DNS and reversible Storage Sense changes.

- Updates is the start page. Windows and winget share one scan, with separate results, selective app upgrades, restart status and run history. Office and Store updates are available under More update options.
- About includes the license, disclaimer, repository and a manual release check.
- Install FieldKit saves a portable copy, launch shortcuts and a PowerShell update launcher. GUI and CLI update runs use the same machine preferences, logs and history.

## [2.0.1] - 2026-11-11

### Security

- The support kit's signature check now requires the signing certificate to
  chain to one of Microsoft's own roots. Before, a valid signature in the name
  "Microsoft Corporation" was enough, which any root trusted by the PC could
  have issued.

### Changed

- `System.Management` and `System.ServiceProcess.ServiceController` updated
  from 10.0.11 to 10.0.15. Dependabot is told to skip major versions of these
  two, so the app stays on the .NET 10 LTS line it ships its runtime from.
- Test packages updated: xunit 2.9.3, xunit.runner.visualstudio 4.0.1,
  Microsoft.NET.Test.Sdk 18.11.1.

## [2.0.0] - 2026-11-11

FieldKit becomes a four-page app: Maintain, Apps, Support kit and Reports.

### Added

- **Apps page.** Installs and updates software through winget from a curated
  catalog (`FieldKit/Catalog/apps.json`), with bundles and a list of other
  installed apps that have updates. Nothing installs before a confirmation that
  names every change.
- **Support kit page.** Downloads selected Sysinternals tools from Microsoft,
  verifies each program's Microsoft signature, and writes text snapshots of the
  PC (system, network, installed apps, startup items, recent errors) into
  `C:\FieldKit`. Zip for sharing and Remove kit are included.
- **Reports page.** Lists every maintenance run, app install and kit build with
  its result, duration and log.
- **Stop button** on every long-running job. The current step is ended and the
  rest are marked skipped.
- Per-step status, elapsed time and result on each row, and a summary card in
  the window instead of a message box.
- A notice when FieldKit is running as a different account from the one signed
  in at the desktop.
- Unit tests (`FieldKit.Tests`) for winget parsing, the catalog, and task
  result logic. CI runs them.
- `--page maintain|apps|kit|reports` opens FieldKit on that page.

### Security

- The kit folder is created owned by Administrators with a protected ACL (SYSTEM
  and Administrators full control, Users read-only). FieldKit runs elevated and
  deletes in this folder, so a standard user must not be able to plant a link
  in it. A folder that already exists and is not owned by Administrators or
  SYSTEM, or that anyone else can write to, is never adopted or repaired: it is
  renamed to `FieldKit.untrusted-<timestamp>` with its contents untouched, and
  a fresh folder is created.
- Subfolders are checked for links again at each use, the zip walk never
  follows a link, and a link found where the log folder should be is removed as
  a link without touching its target.
- Clear temporary files no longer deletes folder trees in `C:\Windows\Temp`.
  Any user can write there, and a folder swapped for a junction partway through
  a delete would have had its target emptied with administrator rights. Only
  loose files are removed from the shared temp; folder trees are removed only
  from the elevated account's own temp. This also affected 1.x.
- Downloaded Sysinternals archives are filtered by content. Every Windows
  program in the archive, whatever its extension, must be Microsoft-signed or
  the download is rejected; `.txt` files are kept; everything else (help files,
  scripts, shortcuts) is removed.
- winget is run only when its alias is the reparse point Windows creates.
  PowerShell steps load modules only from the PowerShell install folder, and
  temp folders come from known-folder paths rather than environment variables.
- Closing FieldKit during a run now stops the job and waits for its summary.
  Before, the window closed and DISM or an installer carried on unwatched.
- Releases can only be built with the administrator manifest: the development
  switch that removes it applies to Debug builds alone.

### Changed

- One theme file (`FieldKit/Themes/Theme.xaml`) now holds every colour and
  control style. The task grid is replaced by a grouped checklist.
- Logs moved from `%TEMP%` to `C:\FieldKit\Logs`.
- App updates moved from a mid-run dialog on the Maintain page to the Apps page,
  so a maintenance run no longer waits on a dialog.
- Windows Update now asks the Windows Update Agent what is pending, lists it,
  and opens Settings. It no longer calls the undocumented `UsoClient`.
- Clear temporary files leaves anything changed in the last 24 hours alone.
- Folders, files and links are opened through Explorer rather than started from
  the elevated process.
- PowerShell steps are passed with `-EncodedCommand`.

### Fixed

- Create restore point reported success when Windows silently skipped it (one
  already existed from the last 24 hours), and treated any output containing
  "24" as that case. It now compares restore point sequence numbers.
- Check system files could never read its own result: `sfc` writes UTF-16 when
  redirected and was decoded as a single-byte encoding, so every run fell
  through to "SFC completed".
- Clear temporary files returned a warning on nearly every run because the open
  log file in `%TEMP%` counted as a locked item, and each run deleted the logs
  of earlier ones.
- winget's update list was parsed by fixed column offsets, which broke on
  non-Latin app names and when winget omitted the Source column. Rows are now
  read from the right, and package IDs are validated before use. Upgrades pass
  `--exact`.
- winget output was decoded with the wrong encoding.
- The licence dialog showed "v1.0" regardless of version.
- A failed winget scan looked like a clean one. Exit codes are now read, an
  unknown installed state shows as "Not checked" instead of "not installed",
  and FieldKit says so when winget announces more updates than it could read.
- Results that claimed too much: pending Windows updates, a Store request the
  Store refused, and a Recycle Bin emptied for the administrator account rather
  than the signed-in user now show as "Check", not "Done". A failed event-log
  query is no longer written up as "no errors", and a timeout is no longer
  labelled as the Stop button.
- A temp folder was judged by its own timestamp, which only changes when its
  direct children do. Its age is now the newest write anywhere inside it.
- A row could stay at "Running" after an unexpected failure, and the Apps page
  could stay on "Checking" for the whole session.
- The Recycle Bin step treated any error text containing "empty" as "already
  empty".

### Removed

- `WingetUpdateWindow` and the "Update Installed Apps" maintenance step, both
  replaced by the Apps page.

## [1.1.0] - 2026-08-15

Maintenance release. No new operations — this moves the runtime off a version
heading for end of support and fixes two defects found during review.

### Changed

- Runtime moved from .NET 9 to .NET 10 (LTS). .NET 9 reaches end of support on
  2026-11-10; because FieldKit publishes as a self-contained single file, the
  runtime is embedded in the exe, so shipping on .NET 9 past that date would
  hand every downloader an unpatched runtime. .NET 10 is supported through
  2028-11-14.
- `System.Management` and `System.ServiceProcess.ServiceController` updated from
  9.0.0 to 10.0.11.
- `global.json` sets .NET 10 as the minimum SDK, so a build on an older SDK
  fails immediately with a clear message. It is a floor rather than a pin by
  design: the SDK in use determines which runtime version is embedded in the
  self-contained exe, and a self-contained app only receives runtime fixes when
  it is rebuilt, so tracking forward is the safer default.

### Fixed

- Removed a duplicate `Logger` instance. `MainWindow`'s parameterless
  constructor created its own logger, and the real constructor chained through
  it before replacing the field, leaving an undisposed `StreamWriter` behind.
  The visible symptom was an empty `FieldKit-*.log` file appearing next to the
  exe on every launch.
- Unhandled exceptions on the UI thread are now caught, written to the log, and
  reported with the log path, instead of closing the app without explanation.
- A run that stops early now says so. Previously the status bar read "Run
  complete" at 100% whether or not the run finished; an interrupted run reports
  "Run aborted", marks the operations that did not finish, and shows what went
  wrong instead of a completion summary.
- Closing the window mid-run no longer disposes the cancellation token while the
  run loop is still using it. Every remaining operation used to fail with
  `ObjectDisposedException`, which read in the log as many broken operations
  rather than one lifecycle bug.

### Added

- CodeQL static analysis, running on every push and pull request to `main` plus
  a weekly schedule.
- Continuous integration now verifies the published single-file artifact, not
  just `dotnet build`. Single-file packing, self-contained runtime bundling, and
  compression have their own failure modes that a plain build never exercises.
- Issue and pull request templates.
- This changelog.

## [1.0.0] - 2026-04-06

First release.

### Added

- 12 maintenance operations across cleanup, updates, and system health.
- Presets for focused runs: All, Cleanup, Updates, Health, Defaults.
- WPF interface with a Fluent dark theme.
- System Information panel with export.
- Timestamped log file for every run.
- Security hardening: absolute paths for system binaries, and symlink and
  junction protection on temp cleanup.

[1.1.0]: https://github.com/tsudo/fieldkit/releases/tag/v1.1.0
[1.0.0]: https://github.com/tsudo/fieldkit/releases/tag/v1.0.0
