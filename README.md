# pxd Update Fixer

Windows Update problems explained in plain English, then fixed. It reads why updates fail (the error codes, the services, the settings that steer them, the space they need) and tells you what each finding means and what helps. When something needs fixing, the **Fix** page runs the standard Windows Update reset and, if needed, DISM and SFC, one step at a time: each step is shown with everything it will do, and runs only when you confirm it.

<p align="center">
  <img src="docs/screenshots/overview.png" width="760" alt="pxd Update Fixer under the dark pxd title bar: a sidebar with Overview, Update history, Services and settings and Fix; four stat cards (6 need attention, 5 failed updates, 6.9 GB free on C:, last update 40 days ago) and a list of findings: Windows Update disabled, a cumulative update failing three times with 0x800F0922, a proxy error, a restart waiting, low space and a damaged component store">
</p>

## Features

- **Diagnose (read only, no administrator rights needed):**
  - **Update history** of the last 90 days from the Windows Update client's events (19 installed, 20 failed), with every **error code explained**: a table of 70 common Windows Update, servicing and upgrade codes (0x80070002, 0x8024402C, 0x800F0922, 0x80073712, 0x800F081F, 0x80240034, 0x8007000D and more) with what each means and what to do. Unknown codes get a best guess from their family (Windows Update, servicing, upgrade, or Windows' own message for 0x8007 codes). A failure that installed later is not reported; the same update failing three times is.
  - **Services** Windows Update needs (wuauserv, bits, cryptsvc, msiserver, UsoSvc, TrustedInstaller, WaaSMedicSvc): running or not, start type, and Windows' default.
  - A **restart waiting** (Windows Update, component servicing, pending.xml), **free space** on the system drive, the size of the **download cache** (SoftwareDistribution) and **catroot2**, and copies left by earlier resets.
  - **Group policy** (HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate): a WSUS server, NoAutoUpdate, deferrals, TargetReleaseVersion and more; **paused** updates; a **metered** connection; the **last successful check and install**.
  - **Servicing errors** from the end of CBS.log and the Setup event log.
  - On request: the **updates waiting** to install (asks Windows Update, gives up after 2 minutes) and **DISM /CheckHealth** (needs administrator rights).
- **Fix (needs administrator rights, every step confirmed):**
  - **Reset Windows Update components:** stop wuauserv, bits, cryptsvc and msiserver; rename SoftwareDistribution and catroot2 to `.old-<date-time>` copies; clear the BITS queue; put changed service start types back to Windows' defaults; start the services again. pending.xml is never touched, WaaSMedicSvc is left alone (Windows protects it), and no DLLs are re-registered (modern Windows doesn't need it).
  - **Delete copies from earlier resets** (only when you tick it; the copies made by this run are always kept).
  - **DISM /Online /Cleanup-Image /RestoreHealth** and **sfc /scannow**, with progress and a one-line verdict.
  - **Check for updates now** (UsoClient StartScan).
  - A **log** of every action and its result.
- **Send feedback** from the sidebar: report a problem, ask a question or suggest an idea without leaving the app. You get a ticket number and a page to follow it, plus an answer by email if you leave an address. Diagnostic info (app version, system, whether it runs as administrator, and its settings) is included only if you leave it ticked, and you can read it first.
- **pxd standard:** dark pxd title bar, remembers its window, one copy at a time, installed and kept up to date by **[pxd Toolkit](https://github.com/pxdtek/pxdToolkit)**.

| Update history | Fix: confirm each step |
| --- | --- |
| <img src="docs/screenshots/history.png" width="420" alt="Failed installs with their codes; the selected cumulative update failed with 0x800F0922, with what it means and what to do"> | <img src="docs/screenshots/confirm.png" width="420" alt="The Fix page: steps ticked on the left, and a card that lists everything the reset will do, with Run this step, Skip it and Stop here"> |
| **Fix: the log** | **Services and settings** |
| <img src="docs/screenshots/fix.png" width="420" alt="The log after the reset, DISM and a check for updates: every service stopped and started, both folders renamed, the BITS queue cleared, start types reset, DISM repaired the component store"> | <img src="docs/screenshots/services.png" width="420" alt="The update services with their state, start type and Windows' default (Windows Update disabled), the group policies set, and two updates waiting"> |

## PowerShell edition (nothing to install)

```powershell
irm pxdtek.com/uf | iex
```

A console version in [cli/pxdUpdateFixer.ps1](cli/pxdUpdateFixer.ps1) for Windows PowerShell 5.1 and PowerShell 7 that runs in memory on any PC. The diagnosis works in any PowerShell window; **the fix needs an administrator PowerShell** (right-click Start > Terminal (Admin), then run the line above). It has the same error-code table, the same findings and the same fix steps, each shown and confirmed first. It saves nothing; with `PXD_INMEMORY=1` (the pxd Toolkit console) `-Report` shows the report instead of saving it. It works when run as SYSTEM (remote tools) too.

```powershell
& ([scriptblock]::Create((irm pxdtek.com/uf))) -Diagnose                  # print the diagnosis and exit
& ([scriptblock]::Create((irm pxdtek.com/uf))) -Report wu.txt -Pending    # save it, waiting updates included
& ([scriptblock]::Create((irm pxdtek.com/uf))) -Explain 0x800F0922        # explain one code
& ([scriptblock]::Create((irm pxdtek.com/uf))) -Fix -Steps reset,dism,sfc,scan        # asks before each step
& ([scriptblock]::Create((irm pxdtek.com/uf))) -Fix -Steps reset -Yes                 # no questions (SYSTEM, remote tools)
```

`-Steps` takes `reset`, `deleteold`, `dism`, `sfc` and `scan`.

## Supported systems

| System | Status | Notes |
| --- | --- | --- |
| Windows 11, x64 | **Diagnosis tested** | The fix is tested on a fake folder tree with fake services (see below). |
| Windows 10, x64 | Should work, untested | Same services, folders and events. |
| Windows Server 2016 and later | Should work, untested | Often WSUS-managed: the diagnosis says so. |

## Install

- **With [pxd Toolkit](https://github.com/pxdtek/pxdToolkit)** (recommended): pick pxd Update Fixer and press Install. The Toolkit keeps it up to date.
- **By hand:** download `pxdUpdateFixer-<version>-win-x64.zip` from [Releases](https://github.com/pxdtek/pxdUpdateFixer/releases), unzip it anywhere and run `pxdUpdateFixer.exe`. It needs the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

The app asks for administrator rights when it opens (the fix needs them). Say no, or start it with `--no-elevate`, and it still diagnoses; the Fix page then offers to restart it as administrator. Each time it starts, it checks for a newer release (at pxdtek.com, or GitHub when pxdtek.com can't be reached) and installs it into its own folder before opening; it just opens when offline. Set `PXD_NO_UPDATE=1` to turn that off.

Only the window's size and place are kept, in `%APPDATA%\pxdUpdateFixer`.

## Build

```powershell
dotnet build -c Release
# the exe's icon (optional; a fresh clone builds without it)
bin\Release\net10.0-windows\pxdUpdateFixer.exe --write-icon Assets\pxdUpdateFixer.ico
```

## Testing

The fix is written so it can be tested without touching Windows: everything it does goes through a set of folders (Windows, ProgramData), a service controller and a command runner that the tests replace with fakes.

- **App:** `pxdUpdateFixer.exe --self-test <folder>` checks the error-code table and HRESULT formatting, reads canned events and CBS.log text, checks the findings, then runs **the whole fix against a fake Windows tree** inside the test folder with fake services and fake DISM / SFC / UsoClient: services stopped before the renames, both folders renamed with the timestamp, BITS queue cleared, start types reset, WaaSMedicSvc and pending.xml untouched, declined and stopped steps, a service that won't stop, older copies deleted only when confirmed. It then reads this PC's real state **read only** (no pending-updates search, no DISM), and renders the window to PNGs off-screen (nothing appears on screen). Add `--sample` for the made-up data used in the screenshots. Exit code 0 = all passed; the report is `report.txt` in the folder.
- **PowerShell edition:** set `PXDUF_TEST_ROOT` to a folder with a fake tree (`Windows\SoftwareDistribution`, `Windows\System32\catroot2`, `ProgramData\Microsoft\Network\Downloader`) and a `services.json` fake service layer (`{"wuauserv":{"Status":"Running","Start":"Disabled","WontStop":false}, ...}`). Services, DISM, SFC and UsoClient are then never touched; every call is written to `journal.log` in that folder, and the fix runs without administrator rights. Event logs and policies are still read (read only) from the PC.

```powershell
$env:PXDUF_TEST_ROOT = 'C:\temp\uf-fake'
powershell -NoProfile -Command "& ([scriptblock]::Create([IO.File]::ReadAllText('cli\pxdUpdateFixer.ps1'))) -Fix -Steps reset,deleteold,dism,sfc,scan -Yes"
```
