# xBackup

**xBackup is a Windows backup and recovery application for local PCs, Linux servers, and optional Google Drive offsite storage.** It combines versioned local snapshots, ReFS-formatted VHDX containers, an SQLite catalog, incremental SSH-based server backups, and Google Drive synchronization in one dark-themed desktop application.

xBackup is built to solve a practical problem: keeping recoverable copies of important development and personal data without relying on a single backup destination or repeatedly copying unchanged files.

> **New computer?** Follow the [complete xBackup setup guide](Guide.md) for cloning, installation, local backup configuration, optional Ubuntu/xServer SSH backups, and Google Drive OAuth setup.

## What it does

### Local Windows backups
- Creates expandable VHDX backup containers and formats them with ReFS (with automatic NTFS fallback, detected and reported accurately).
- Stores versioned snapshots and file metadata in an SQLite catalog.
- Supports point-in-time restore of individual files and directories with SHA-256 integrity verification before overwriting target files.
- Supports fast size + timestamp change detection as well as an optional strict source SHA-256 verification mode, plus mid-copy mutation detection and retries.
- Consolidates expired snapshots via crash-safe staged promotion so retained recovery points keep every required version intact.
- Includes configurable exclusions for caches, temporary files, build output, and other noisy directories.

### Linux / Server backups
- Connects to Linux hosts over SSH.
- Scans configured remote paths and transfers changed data incrementally.
- Stores the server backup in its own local VHDX container.
- Avoids retransferring unchanged files between runs.

### Optional Google Drive offsite backup
- Connects to the user's Google account using OAuth 2.0.
- Synchronizes configured local folder mappings with Google Drive.
- Supports upload-only and two-way synchronization modes.
- Maintains a local SQLite metadata index and uses the Google Drive Changes API for incremental remote change detection.
- Uses resumable uploads and local file hashing to reduce unnecessary transfers.
- Supports configurable conflict handling, exclusions, and safeguards around deletion.

Google Drive is optional. When enabled, files selected by configured folder mappings are transmitted to the Google account authorized during setup. Local VHDX backups and SSH backups remain separate destinations.

## Privacy and security

- No account is required for local or SSH backup features.
- Google Drive access is opt-in and requires the user to configure OAuth credentials and authorize an account.
- Google Drive OAuth tokens, settings, and the local Drive index are stored in the current Windows user's local application data directory, not in the repository.
- The Drive integration currently requests Google's broad `drive` OAuth scope to support synchronization and management of selected Drive content. Review the requested permissions before authorizing.
- The project does not intentionally implement analytics or telemetry. Review source code and dependencies before deploying in environments with strict privacy requirements.
- Never commit OAuth client secrets, credentials JSON files, access/refresh tokens, local settings, databases, backup data, or signing certificates.
- See [PRIVACY.md](PRIVACY.md) for the data-handling summary.

Default application data location: `%LOCALAPPDATA%\SmartBackupEngine\`

This directory contains Google Drive settings, OAuth token data, the local Drive index database, and offsite scan results. Protect it as you would other application credentials and configuration.

## Google Drive API quotas

Google Drive API limits are assigned to the Google Cloud project used by the OAuth client. They are **not increased by a Google AI Pro / Gemini subscription**. Google storage capacity and API request quota are separate.

Current published Drive API limits:

| Quota | Published limit |
|---|---:|
| Per project, per minute | 1,000,000 quota units |
| Per user, per project, per minute | 325,000 quota units |
| Daily project egress | 1 TiB (documented as not yet enforced) |

Common method costs:

| Drive API operation | Quota units |
|---|---:|
| File metadata read (`files.get`, without media) | 5 |
| File listing (`files.list`, `changes.list`) | 100 |
| File create/update/edit | 50 |
| `files.get` with media download | 5 |
| `files.download` / export methods | 200 |

These are Google's published baseline values; check the selected Cloud project's Quotas page for the actual limits assigned to that project. Other applications using the same project and Google account can also consume quota.

If Google returns HTTP 403 (user rate limit exceeded) or HTTP 429 (rate limit exceeded), clients should use truncated exponential backoff. See Google's [Drive API quotas](https://developers.google.com/workspace/drive/api/guides/quotas) and [error handling guide](https://developers.google.com/workspace/drive/api/guides/handle-errors).

**Important:** xBackup separates Drive storage usage from API request quota:
- The Drive storage indicator (`About.Get`) reports Google Drive storage consumption, not API request quota.
- The in-app **Estimated API Quota (xBackup-Observed)** meter tracks a rolling 60-second estimate of requests made by xBackup itself (including retries) against configurable warning (default 80%) and critical (default 95%) thresholds. It cannot see calls made by other applications sharing the same Cloud project.
- When Google returns HTTP 403 rate-limit errors (`userRateLimitExceeded`) or HTTP 429, xBackup automatically applies shared truncated exponential backoff with jitter (respecting `Retry-After`) and defers affected remote operations if retries are exhausted.

Check the quota assigned to your OAuth project's Drive API in the [Google Cloud Console](https://console.cloud.google.com/apis/api/drive.googleapis.com/quotas).

## Requirements
- Windows 10/11 (64-bit).
- .NET 8 Windows Desktop runtime, unless using a self-contained publish.
- Administrator privileges for VHDX mounting and management.
- ReFS support for the VHDX backup-container workflow.
- SSH access to a Linux server for optional server backups.
- A Google Cloud project with the Google Drive API enabled and an OAuth client configured for optional Drive synchronization.

## Build

Run from the repository root in PowerShell:

```powershell
# Build Release executable and deploy locally
.\.build.ps1

# Build a standalone single-file Windows x64 publish
.\.build.ps1 -Publish -SingleFile

# Run the automated unit test suite
dotnet test xBackup.slnx -c Release

# Build the Windows installer (requires Inno Setup 6)
.\.build-Installer.ps1
```

## Project layout
- `GDrive/` — Google Drive API client, HTTP quota/backoff handler, rolling quota tracker, sync engine, local index, and offsite scanning.
- `Models/` — snapshot, file-version, and backup data models.
- `LocalBackupEngine.cs` & `RetentionEngine.cs` — incremental snapshot engine and crash-safe merge-forward retention.
- `RestoreEngine.cs` — SHA-256-verified point-in-time restore workflow.
- `MainWindow.xaml*` — primary WPF application interface.
- `ServerBackupEngine.cs` — incremental SSH-based Linux server backup.
- `BackupCatalog.cs` — local snapshot and version catalog.
- `xBackup.Tests/` — automated xUnit tests for backup, retention, restore, and Drive quota/rate-limit handling.

## License
Licensed under the [GNU General Public License v3.0](LICENSE).
