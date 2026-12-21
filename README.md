# DeepSeekCHAN — Windows All-in-One Toolkit

**English** | [简体中文](README.zh-CN.md)

DeepSeekCHAN is a **Windows All-in-One Toolkit**: disk cleanup, registry cleanup, driver management, application management, Windows features / updates / power plans, deployment, imaging, a self-developed NTFS defragmentation engine and detailed hardware information — all in a single Fluent (WinUI 3) application with a custom Mica title bar.

> Free for personal use. Commercial use is prohibited.

## Modules

| Module | Description |
|---|---|
| Home | Landing page with mascot and greeting |
| Hardware info | CPU (processor / mainboard / memory / SPD), disks (NVMe & ATA SMART, USB bridges), GPU (graphics card / sensors / advanced sections matching GPU-Z) |
| Defragmentation | Three engines — Windows (defrag.exe), O&O Defrag (optional, bring your own files), DSH (built-in NTFS cluster mover with 7 methods) — plus a live cluster map |
| Disk cleanup | Dism++ rule set with expert entries, differential engine and CompactOS |
| Registry cleanup | Scan and remove invalid registry entries |
| Driver management | Driver Store enumeration / install / delete / export (DriverStore Explorer based) |
| Applications | Multi package manager support via UniGetUI (WinGet, Scoop, Chocolatey, Npm, Pip, Cargo, …); forced uninstall and evidence-based residue cleanup for files, shortcuts, registry entries and orphaned shell-extension registrations |
| Windows features / updates / power plans | DISM and system API wrappers |
| Deployment / Imaging | Image deployment and ISO/ESD handling |
| Advanced run | Launch programs elevated or as another user |

## Screenshots

| | |
|---|---|
| ![Home](docs/screenshots/home.png) | ![Hardware](docs/screenshots/cpu.png) |
| ![GPU](docs/screenshots/gpu.png) | ![Disks](docs/screenshots/disk.png) |

## Download

Grab the latest self-contained build from [Releases](https://github.com/SangonomiyaSomi/DeepSeekCHAN/releases).
Unzip and run `DeepSeekCHAN.exe` (administrator is required by the manifest).

## Build

Requirements: Windows 10 19041+ / Windows 11, .NET SDK 10, Windows App SDK.

Third-party upstream sources are not vendored (size and licensing). Clone them next to this repository so the project references resolve:

```powershell
git clone https://github.com/marticliment/UniGetUI.git ..\UniGetUI
git clone https://github.com/lostindark/DriverStoreExplorer.git ..\DriverStoreExplorer

dotnet build app/DeepSeekCHAN.App.csproj -c Debug -p:Platform=x64
```

Output: `app/bin/win-x64/Debug/DeepSeekCHAN.exe`.

Release package:

```powershell
./scripts/build-release.ps1
```

### Optional: O&O Defrag engine

O&O binaries are **not** redistributed. Drop `oodcmd.exe`, `oodcmdrs.dll`, `oodag.exe`, `oodagrs.dll` (and optionally `license.json` / `registry.json`) from a licensed installation into `app/Assets/OODefrag/`; see the README in that folder. Without them the O&O engine is hidden automatically.

## Repository layout

```
app/                  Main WinUI 3 project
  Assets/             Icons, i18n, Data.xml, OODefrag (optional)
  Services/           Defrag, Hardware, Rules, Drivers, …
  Views/              XAML pages
docs/                 Reverse-engineering notes and screenshots
img/                  Logo and mascot artwork
tools/data/Data.xml   Dism++ cleanup rule data
scripts/              Release build script
temp/                 Local scratch scripts and captures (git-ignored)
```

## Credits & license

**Project team**
- [SangonomiyaSomi](https://github.com/SangonomiyaSomi) — ideas, direction and review
- **DeepSeek Harness** — coding agent harness used to build, test and document this project
- **DeepSeek-V4.1-Flash** — language model powering that agent

> GitHub's *Contributors* graph is generated from Git commit authors, so it can only list GitHub accounts. Tools and models that helped without authoring commits are credited here instead.

- Cleanup rules based on [Dism++](https://github.com/Chuyu-Team/Dism-Multi-language)
- Package manager engine from [UniGetUI](https://github.com/marticliment/UniGetUI)
- Driver management based on [DriverStore Explorer](https://github.com/lostindark/DriverStoreExplorer) (GPL-2.0)
- Icons and mascot belong to their original authors

Project code: free for personal use, no commercial use, no warranty. See [LICENSE](LICENSE).
