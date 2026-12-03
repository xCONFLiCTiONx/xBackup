# xBackup

**xBackup is a fast, automated Windows backup engine that snapshots your PC and Linux home servers into isolated, ReFS-formatted VHDX virtual disk containers with point-in-time versioned restore.**

Instead of scattering loose files across external drives or paying monthly cloud storage fees, xBackup combines block-cloned ReFS Dev Drive VHDX containers, a SQLite file-version catalog, smart developer exclusions, and incremental SSH server cloning inside a clean dark-themed desktop app.

---

## Why xBackup?

- **Plain file copies waste space and lose history** — overwriting files gives you zero rollback if a file is corrupted or accidentally deleted.
- **Cloud backup tools throttle speeds and charge recurring fees** — uploading hundreds of gigabytes over residential internet is slow and puts private files on third-party servers.
- **Developer machines drown backups in noise** — browser caches, temp folders, `node_modules`, and `bin/`/`obj/` trees bloat backup sizes unnecessarily.
- **xBackup keeps everything fast, local, and versioned** — storing incremental snapshots inside self-contained ReFS VHDX disks with verified dismount and built-in point-in-time recovery.

---

## Key Features

- **ReFS & Dev Drive VHDX Containers** — Dynamically provisions expandable VHDX virtual disks formatted with Microsoft's Resilient File System (ReFS) and Dev Drive optimizations, then mounts on demand and verifies clean dismount when finished.
- **SQLite Snapshot & Version Catalog** — Tracks every snapshot, file path, timestamp, hash, and change type in a dedicated SQLite catalog so you can browse historical versions and spot corrupted files.
- **Point-in-Time Restore Browser** — Pick any historical snapshot in the built-in Restore Window to recover individual files or full directories back to their original paths or a custom target folder, preserving timestamps.
- **Incremental xServer SSH Cloning** — Pulls incremental backups from a remote Linux or xServer host (such as `xserver.local`) over SSH into its own isolated VHDX container, transferring only changed files.
- **Intelligent Real-Time Exclusions** — Automatically skips gigabytes of temporary files, logs, browser caches, swap files, and developer build folders (`node_modules`, `bin/`, `obj/`).
- **Unattended Scheduling & Tray Operation** — Registers Windows Task Scheduler jobs (`WakeToRun`), prevents system sleep during active runs via `SetThreadExecutionState`, and minimizes cleanly to the system tray.

---

## How It Works

1. **Configure Targets & Schedule** — Choose your local backup scope (such as your user profile and shared program data), VHDX destination path, optional SSH server settings, and daily schedule.
2. **Mount & Snapshot** — xBackup mounts the ReFS VHDX container, scans for new or modified files while filtering out junk and build artifacts, and records a new snapshot in the SQLite catalog.
3. **Clone Remote Servers (Optional)** — Connect over SSH to incrementally mirror your LAN Linux server into a dedicated VHDX container without re-copying unchanged data.
4. **Verify Dismount & Restore Anytime** — When finished, xBackup verifies the VHDX is cleanly unmounted to protect against drive corruption, and lets you restore any file version on demand.

---

## Privacy & Security

- **100% Local Storage** — Your files and snapshots stay on your own drives and local network; nothing is ever uploaded to third-party cloud servers.
- **Isolated VHDX Containers** — Keeping backups inside unmounted VHDX files reduces accidental modification and keeps backup volumes cleanly separated from everyday drives.
- **Zero Telemetry & No Accounts** — Runs completely offline for local backups with no analytics, tracking, or required sign-ins.
- **Open & Auditable** — Licensed under GPL-3.0 with transparent C# source code and local-only configuration.

---

## How It Compares

| Capability | Typical Backup Utilities | xBackup |
|---|---|---|
| **Storage Format** | Loose folders or proprietary cloud blobs | Isolated, ReFS Dev Drive VHDX containers |
| **Version History** | Overwrites files or requires paid tiers | Built-in SQLite snapshot & file-version catalog |
| **Developer Exclusions** | Copies `node_modules`, `bin/`, and caches | Built-in smart exclusions for dev & temp noise |
| **PC + Home Server** | Separate tools for Windows and Linux | Unified Windows PC snapshots + SSH server cloning |

---

## Tech Stack

- **Framework**: .NET 8.0 Windows (WPF)
- **Language**: C# 12
- **Catalog**: SQLite (`Microsoft.Data.Sqlite`)
- **System Integration**: Windows PowerShell / VHDX Volume Management, Task Scheduler, `H.NotifyIcon.Wpf`

## Build & Install

Run from the repository root in PowerShell:

```powershell
# Build Release executable
.\.build.ps1

# Build Windows installer (xBackup-Setup.exe)
.\.build-Installer.ps1
```

## License

Licensed under the **GNU General Public License v3.0 (GPL-3.0)**. See [LICENSE](LICENSE) for details.
