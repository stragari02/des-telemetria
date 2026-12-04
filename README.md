# des-telemetry

A Windows app that helps you **see and control what data your PC sends**, **find suspicious things** and **keep the computer clean**. Before changing anything, the app saves how it was, so **everything can be undone**.

The app and the scripts are available in **English** (default) and **Spanish**: choose the language in *Settings › Language*.

## What you can do

**Privacy**
- **Telemetry:** see what data Windows and your programs send, and turn it off with a switch.
- **Network:** which programs connect to the Internet and where to. You can block the ones you want.
- **DNS queries by app:** which sites each program tries to reach.
- **Metadata cleaner:** removes the GPS location and other hidden data from your photos and documents. It makes a clean copy and does not touch the original.
- **Privacy in use:** which apps used your camera, microphone or location, and when.

**Security**
- **Persistence:** everything that opens by itself when the computer starts.
- **Hardening:** a score from 0 to 100 of the Windows protections and how to improve it.
- **Security events:** suspicious things that happened on the computer (new accounts, cleared logs…).
- **Local network scanner:** which devices are on your network and which ports they have open.
- **File analyzer:** checks your downloads. If it finds a virus, you can **disinfect** it, put it in **quarantine** or **delete** it, and it stops it first if it is running.

**System**
- **PC cleaner:** deletes temporary files and caches that are of no use.
- **Disk space:** duplicate files, empty folders, huge files and leftovers of old projects. It also cleans other Windows, Linux (WSL) or Docker installations on the computer.
- **Shortcuts and paths:** broken shortcuts and folders that are left over in the PATH.
- **System health:** state of the disks, pending updates and serious Windows errors.
- **Saved sessions:** everything the app has changed, to undo it whenever you want.
- **Processes:** what is running right now and who signed it.

**Settings**
- **Themes:** a futuristic HUD look with five color schemes (Neon HUD, the default, Plum Moon, Fjord Mist, Amber Sprout and Paper Crane), and an optional **glass** effect: the desktop shows through the window, blurred (acrylic).
- **Language:** English or Spanish.

## Getting started

You need Windows 10 or 11. To build the app you need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
.\App.ps1          # builds the app the first time and opens it
.\App.ps1 -Admin   # the same, with administrator rights
```

Without administrator rights the app works the same, but some system settings can only be viewed, not changed. The button at the top right opens it again as administrator.

Prefer the console? There are also scripts without a window:

```powershell
.\Audit.ps1             # checks the computer and creates a report (changes nothing)
.\Apply.ps1 -WhatIf     # shows what it would change, without changing it
.\Apply.ps1             # applies the recommended settings (saves a backup)
.\Revert.ps1            # undoes the last change
```

The scripts use the language chosen in the app (English if none was chosen). Add `-Language es` or `-Language en` to override it.

## Is it safe?

- **You can always go back.** Before every change the previous state is saved. You undo it from «Saved sessions» or with `Revert.ps1`.
- **It does not delete your things without warning.** What it removes goes to the recycle bin; only temporary files and caches are deleted directly, because programs create them again.
- **It does not uninstall programs** or touch the Windows antivirus or Windows Update.
- **It has no telemetry** and does not send your data to any server.
- **Your data stays on your PC.** Backups, analysis results, quarantine and reports are saved in local folders that are never uploaded to this repository (see `.gitignore`).

> **Warning.** This app changes sensitive settings of Windows and your programs, and every tool that does so shows a warning. Know the consequences before enabling or disabling anything: changes are designed to be reversible, but they can still affect how your computer works. Use it at your own risk; the developer is not responsible for the consequences.

### Coming from the Spanish version

Data saved by earlier versions (`respaldos/`, `escaneo/`, `cuarentena/`, `reportes/`) is converted automatically the first time the app or a script starts: backups keep working and can still be undone. The original folders are moved, untouched, to `legacy/`, and what was done is written to `data/migration.log`.

## How it is organized

| Folder or file | What it is |
|---|---|
| `app/DesTelemetria.App/` | The app (WinUI 3 and .NET 8) |
| `lib/` | The engine used by the PowerShell scripts, and `legacy.json` (names used by the Spanish version) |
| `lang/es/` | Spanish translations, shared by the app and the scripts. The English text is the key |
| `catalog.json` | The settings that are checked. It has two parts: **Controls**, which apply to any computer, and **Rules**, which only turn on if the app finds that program or manufacturer on your computer (for example, the Dell tips only appear if you have Dell software). To add a setting, add an entry in the right part; its texts in other languages go in `Translations` |
| `signatures.json` | Hints to recognize app telemetry |
| `Audit.ps1`, `Apply.ps1`, `Revert.ps1`, `App.ps1` | The scripts |

## Credits

The icons are from [Font Awesome Free](https://fontawesome.com) 7.3.1: icons under the CC BY 4.0 license and fonts under SIL OFL 1.1. Details in `app/DesTelemetria.App/Assets/FontAwesome/LICENSE.txt`.
