# des-telemetria

A Windows desktop app that shows **what your PC sends out, what starts by itself and what is wasting space**, and lets you change it, with a backup taken before every change so **everything can be undone**. Built for people who care about privacy on their own machine and don't want to edit the registry by hand.

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6)
![.NET](https://img.shields.io/badge/.NET-8-512BD4)
![UI](https://img.shields.io/badge/UI-WinUI%203-5C2D91)
![Status](https://img.shields.io/badge/status-active%20development-orange)
<!-- Live demo: not applicable (desktop app). Add a link to a release or a short video here. -->

The app and the scripts are available in **English** (default) and **Spanish**: choose the language in *Settings › Language*.

## Preview

<!-- Add a screenshot or short GIF of the main workflow. Use a clean test machine: no user names, paths or devices of your own. -->
![App Preview](./docs/preview.png)

## The problem

Windows and the programs on it send usage data, start background tasks and pile up files, and the settings that control this are spread across the registry, services, scheduled tasks, the firewall and each vendor's own tools.

The usual ways to deal with it have real downsides:

- **Doing it by hand** means dozens of registry keys and services, and no record of what you changed.
- **"Debloat" scripts** apply everything at once, often with no undo, and break things you didn't know you needed.
- **Separate tools** for each job (privacy, startup items, disk space, network) don't share a backup, so changes can't be undone from one place.

des-telemetria puts these in one app, explains each setting in plain language, applies only what you pick, and saves the previous state first.

## Key features

**Privacy**
- **Telemetry:** see what data Windows and your programs send, and turn it off with a switch.
- **Network:** which programs connect to the Internet and where to; block the ones you want through the Windows firewall.
- **DNS queries by app:** which sites each program tries to reach.
- **Metadata cleaner:** removes GPS location and other hidden data from photos and Office documents, writing a clean copy and leaving the original untouched.
- **Privacy in use:** which apps used your camera, microphone or location, and when.

**Security**
- **Persistence:** everything that starts by itself (Run keys, services, scheduled tasks, Winlogon, IFEO…).
- **Hardening:** a 0–100 score of the Windows protections, with what to change to improve it.
- **Security events:** suspicious events from the Windows logs (new accounts, cleared logs…).
- **Local network scanner:** devices on your network and their open ports.
- **File analyzer:** checks downloads; it can **disinfect**, **quarantine** or **delete** a file, stopping it first if it is running.

**System**
- **PC cleaner:** temporary files and caches.
- **Disk space:** duplicates, empty folders, huge files and leftovers of old projects, including other Windows, WSL or Docker installations.
- **Shortcuts and paths:** broken shortcuts and leftover PATH entries.
- **System health:** disk state, pending updates and serious Windows errors.
- **Saved sessions:** every change the app made, ready to undo.
- **Processes:** what is running and who signed it.

**Across the app**
- **Undo for every change:** the previous state is saved before anything is written.
- **Warning on sensitive tools:** every tool that changes system settings says so before you use it.
- **Works without admin rights:** settings that need elevation are shown read-only, and one button relaunches the app as administrator on the same tool.
- **Console scripts** (`Audit`, `Apply`, `Revert`) that use the same catalog, backups and translations as the app.
- **Themes:** a HUD-style look with five color schemes and optional acrylic glass.

## Architecture

It's a single-process desktop app (a modular monolith) plus a PowerShell module. Both read the same data files and write the same backup format, so a change made in the app can be undone from the console and the other way round.

```mermaid
flowchart LR
    subgraph Data["Shared data files (in the repo)"]
        CAT[catalog.json<br/>controls + rules]
        SIG[signatures.json]
        LANG[lang/es/*.json<br/>English text = key]
        LEG[lib/legacy.json]
    end

    subgraph App["WinUI 3 app (.NET 8)"]
        SHELL[Shell<br/>navigation, themes,<br/>language, dialogs]
        VIEWS[Views<br/>one per tool]
        CORE[Core<br/>scanner, engine, backups,<br/>tools logic, no UI]
    end

    subgraph Scripts["PowerShell 5.1"]
        PS[Audit / Apply / Revert.ps1]
        MOD[lib/DesTelemetria.psm1]
    end

    subgraph Local["Local state (gitignored)"]
        BK[backups/]
        DT[data/]
        QR[quarantine/]
        RP[reports/]
    end

    WIN[(Windows:<br/>registry, services,<br/>tasks, firewall, files)]

    SHELL --> VIEWS --> CORE
    CORE --> CAT & SIG & LANG
    PS --> MOD --> CAT & LANG
    CORE -- "read state / apply" --> WIN
    MOD -- "read state / apply" --> WIN
    CORE -- "save previous state" --> BK
    MOD -- "save previous state" --> BK
    CORE --> DT & QR & RP
```

**Why a monolith:** it's a single-user tool running on one machine, with no server and nothing to scale out. Splitting it into services would only add moving parts and new ways to fail. The boundaries live inside the codebase instead:

- **`Core/`** has no UI code. It holds the scanner, the change engine, backups and each tool's logic, so it can be compiled and tested on its own without WinUI.
- **`Shell/`** owns navigation, the tool registry (`Tools.cs`), themes, language and native dialogs.
- **Views** are thin: they call `Core`, render results and handle user input. Each one is created when you first open it, and implements `Activate`/`Deactivate` so timers and watchers stop when you leave the tool.

**Data-driven settings:** what gets checked is defined in `catalog.json`, not in code. Each control declares a type (`Reg`, `Service`, `Task`, `Firewall`, `EventLog`, `Env`, `Manual`), how to read its state and what value is recommended:
- **Controls** apply to every PC.
- **Rules** only switch on when the scanner finds the matching program or manufacturer. For example, Dell tips only appear on a machine with Dell software.

Adding a setting means adding a JSON entry, not writing code.

**Persistence:** everything stays local in plain JSON files.
- Before applying a control, the engine writes the current value to `backups/backup-<timestamp>.json`, and *Revert* replays it.
- Scan results, caches and settings live in `data/`; quarantined files in `quarantine/`; reports in `reports/`.
- None of these folders are tracked by git.

## Tech stack & key decisions

| Layer / Area | Technology | Why it was chosen |
|---|---|---|
| UI | **WinUI 3** (Windows App SDK 2.7), unpackaged | Native Windows look, acrylic backdrops and good accessibility support. Unpackaged (no MSIX) so it runs from a folder without installation or a store. |
| Runtime | **.NET 8** (C# latest) | Long-term support, and direct access to Win32/COM via P/Invoke for everything WinRT doesn't cover. |
| System access | Registry, `ServiceController`, Task Scheduler COM, firewall COM, `EventLog`, WMI (`System.Management`) | These are the APIs Windows itself uses, so there's no dependency on third-party agents and no hidden network traffic. |
| Console automation | **PowerShell 5.1** module | Comes with every Windows 10/11 install, so the scripts need nothing installed. |
| Data & config | JSON files (`System.Text.Json`, `ConvertFrom-Json`) | Readable, easy to compare in git, and the same format for C# and PowerShell. A database would be overkill for a few hundred controls. |
| Localization | Flat JSON per area, **English text as the key** | Missing translations fall back to readable English rather than an ID, and the same files work in both C# and PowerShell. |
| Icons | Font Awesome Free 7.3.1 (bundled font) | One consistent icon set that works offline. |

## Engineering challenges

### 1. Every change has to be reversible, across two front ends

- **Challenge:** the app and the scripts both change the same settings. A user may apply something in the app and want to undo it from the console months later, after an app update.
- **Root cause:** each control type stores its state differently (registry value vs. service start type vs. task state vs. firewall rule), and some of them don't exist yet at the moment you apply the change.
- **Solution & trade-off:**
  - Before writing anything, the engine saves a typed backup record for each control: its type, target and previous value, including "did not exist".
  - Revert reads that record, not the current catalog, so it keeps working even if the catalog entry changes or disappears.
  - Files that get removed go to the Recycle Bin rather than being deleted outright; only temp files and caches, which programs recreate, are deleted directly.
  - The cost is extra disk writes and more code for each control type, which is acceptable for a tool whose main promise is "you can go back".

### 2. Moving from Spanish to English without breaking users' existing backups

- **Challenge:** the project started in Spanish. Folder names, file prefixes and JSON field names were all Spanish (`respaldos/`, `Fecha`, `Tamano`…), and those backups still have to be revertible after switching everything to English.
- **Root cause:** the backup format is a contract with past versions of the app, not internal state that can simply be renamed.
- **Solution & trade-off:**
  - A one-time migration (`Core/Migration.cs`, mirrored in the PowerShell module) converts old folders and fields using a single map, `lib/legacy.json`.
  - Running it twice changes nothing, and the original folders are moved untouched to `legacy/` with a log in `data/migration.log`.
  - Readers still accept both field names (`Date`/`Fecha`).
  - Dates are parsed with an explicit culture so old files written in Spanish format still load.
  - The cost is a small amount of compatibility code that stays around for a while.

### 3. One translation system for C# and PowerShell 5.1

- **Challenge:** the app and the scripts need the same strings in two languages, without two copies drifting apart.
- **Root cause:**
  - Resource files (`.resw`/`.resx`) aren't practical to read from PowerShell.
  - PowerShell 5.1's `ConvertFrom-Json` fails on JSON keys that differ only by case.
  - A translation with a different `{0}` placeholder than the English text crashes `string.Format` at runtime.
- **Solution & trade-off:**
  - Flat JSON files where the English text is the key. C# uses `T("text")` and the XAML extension `{local:Tr Text='…'}`; PowerShell calls `T 'text'`.
  - Automated checks reject keys that clash only by case, conflicting translations of the same key, and translations that add placeholders.
  - They also confirm every literal string in the code has a Spanish entry.
  - The cost: changing an English sentence also changes its key, so the translation has to be updated at the same time. The checks catch it when that's missed.

### 4. Windows-specific edge cases (smaller, but they caused real crashes)

- **File pickers crashed the app when it ran elevated:**
  - The WinRT `FileOpenPicker` fails in an elevated, unpackaged process, and the exception escaped from an `async void` handler.
  - Replaced it with the classic COM `IFileOpenDialog`, wrapped in error handling.
- **Detail windows fell behind the main window:**
  - Fixed by setting the main window as their Win32 owner (`GWLP_HWNDPARENT`), so they stay above it without being always-on-top.

## Getting started

**Prerequisites**
- Windows 10 or 11 (x64).
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), only needed to build the app.
- PowerShell 5.1 (already on every Windows 10/11 install).

**Run the app**

```powershell
git clone https://github.com/stragari02/des-telemetria.git
cd des-telemetria
.\App.ps1          # builds the app the first time, then opens it
.\App.ps1 -Admin   # same, with administrator rights
.\App.ps1 -Build   # forces a rebuild
```

Without administrator rights the app works the same, but some system settings can only be viewed, not changed. The button at the top right reopens it as administrator.

No environment variables, accounts or API keys are needed. The app doesn't call any server of its own. Its only network activity is:
- reverse DNS lookups, through your normal resolver, to put names on IP addresses;
- the local network scanner, which only talks to devices on your own network;
- an optional "check on VirusTotal" link that opens in your browser when you click it.

**Prefer the console?**

```powershell
.\Audit.ps1             # checks the computer and writes a report (changes nothing)
.\Apply.ps1 -WhatIf     # shows what it would change, without changing it
.\Apply.ps1             # applies the recommended settings (saves a backup first)
.\Revert.ps1            # undoes the last change
```

The scripts use the language chosen in the app (English if none was chosen). Add `-Language es` or `-Language en` to override it.

### Is it safe?

- **You can always go back.** The previous state is saved before every change. Undo it from *Saved sessions* or with `Revert.ps1`.
- **It doesn't delete your things without warning.** Removed files go to the Recycle Bin; only temp files and caches are deleted directly, because programs recreate them.
- **It doesn't uninstall programs** or touch the Windows antivirus or Windows Update.
- **It has no telemetry** and doesn't send your data anywhere.
- **Your data stays on your PC.** Backups, scan results, quarantine and reports are kept in local folders that are never uploaded to this repository (see `.gitignore`).

> **Warning.** This app changes sensitive settings of Windows and your programs, and every tool that does so shows a warning. Know the consequences before enabling or disabling anything: changes are designed to be reversible, but they can still affect how your computer works. Use it at your own risk; the developer is not responsible for the consequences.

### Coming from the Spanish version

Data saved by earlier versions (`respaldos/`, `escaneo/`, `cuarentena/`, `reportes/`) is converted automatically the first time the app or a script starts, and backups can still be undone. The original folders are moved, untouched, to `legacy/`, and what was done is written to `data/migration.log`.

## Project structure

```text
des-telemetria/
├── app/DesTelemetria.App/
│   ├── Core/              # UI-free logic: scanner, change engine, backups, migration,
│   │                      #   one file per tool (Network, Persistence, DiskSpace, Metadata…)
│   ├── Shell/             # navigation, tool registry (Tools.cs), themes, language (Tr),
│   │                      #   native dialogs, window ownership, shared UI pieces
│   ├── *View.xaml(.cs)    # one view per tool; thin layer over Core
│   ├── Assets/            # icons and the bundled Font Awesome font
│   └── App.xaml(.cs)      # startup, migration, global resources and HUD styles
├── lib/
│   ├── DesTelemetria.psm1 # PowerShell engine used by the scripts
│   └── legacy.json        # map of old Spanish names → new English names
├── lang/es/               # Spanish translations, shared by app and scripts
├── catalog.json           # every checked setting: Controls (all PCs) + Rules (per vendor/app)
├── signatures.json        # hints to recognize app telemetry
├── Audit.ps1              # read-only audit + report
├── Apply.ps1              # apply recommended settings (supports -WhatIf)
├── Revert.ps1             # undo from a backup
└── App.ps1                # build (if needed) and launch the app
```

To add a setting, add an entry to the right part of `catalog.json`; its texts in other languages go in `Translations`.

## Testing & quality

- **Automated checks** (a console test runner that compiles the same `Core/` files as the app) cover:
  - catalog integrity: unique IDs, valid types, every control translated;
  - translation rules: valid JSON, no keys that clash only by case, consistent translations, placeholder safety, full coverage of the strings in the code;
  - the legacy migration, run in a temporary folder: field mapping, quarantine move, theme, idempotency.

  The runner is currently kept outside this repository; publishing it with CI is on the roadmap.
- **Static analysis:** the code has been checked with SonarQube for IDE (Sonar C# rules) and Semgrep (`p/csharp`, `p/secrets`, `p/security-audit`). The findings worth acting on were fixed. What's left is style warnings and false positives that were reviewed by hand.
- **Manual testing** of destructive actions is done on a copy of the app and its data, never on real backups.
- **Dry runs:** `Apply.ps1 -WhatIf` shows every change without making it.

## Roadmap

- **Publish the test runner and add CI** (GitHub Actions on `windows-latest`): build, run the checks and run Semgrep on every pull request.
- **Signed releases** as a portable zip, so you don't need the .NET SDK to try the app.
- **Reduce reflection and `dynamic` COM calls** by moving to source-generated interop (`LibraryImport`, `GeneratedComInterface`). This would allow trimming and cut startup time.
- **Scheduled audits** that warn when a Windows update turns a disabled setting back on.

## License & contact

No license has been chosen yet. Until a `LICENSE` file is added, the default copyright rules apply.

The icons are from [Font Awesome Free](https://fontawesome.com) 7.3.1: icons under CC BY 4.0, fonts under SIL OFL 1.1. Details in `app/DesTelemetria.App/Assets/FontAwesome/LICENSE.txt`.

Feedback, bug reports and ideas are welcome: open an issue or reach me on [LinkedIn](https://www.linkedin.com/in/ariel-erick-arteaga).
