# xBackup — Agent Instructions

## Project overview
- xBackup is a Windows WPF application targeting `.NET 8.0-windows`.
- It combines local ReFS/VHDX versioned backups, incremental SSH backups of Linux servers, and optional Google Drive offsite synchronization.
- Keep the three backup destinations and their failure modes distinct. A failure in an optional remote destination must not silently invalidate a completed local backup.
- Preserve the existing dark UI, explicit status logging, cancellation support, and safe restore behavior.

## Privacy and repository hygiene
- Never commit credentials, OAuth client secrets, Google credentials JSON, access/refresh tokens, signing certificates/private keys, user settings, token stores, databases, backup data, logs, or machine-specific paths.
- Google Drive settings and OAuth token data are stored under `%LOCALAPPDATA%\SmartBackupEngine\`; keep these files out of source control.
- Do not add telemetry, analytics, or external data collection without an explicit product decision and clear disclosure.
- Treat Google Drive folder mappings as user-selected data. Explain clearly which files are uploaded and to which authorized account.
- Avoid machine-specific instructions, usernames, home-directory paths, or references to private global agent instruction files in tracked project documentation.

## Local backup invariants

- **Incremental catalog model**: Keep daily snapshots incremental-forever via `BackupCatalog.db`; never convert daily snapshots into full copies or overwrite prior versions.
- **Snapshot & deletion safety**: Never mark a snapshot `Complete` before all file operations and catalog updates succeed, and keep deleted-file tracking scoped to accessible roots/exclusions so missing drives or locked folders never trigger false deletions.
- **Copy & restore integrity**: Preserve SHA-256 verification on copies and restores, mid-copy mutation checks, and temp-file-then-rename behavior.
- **VHDX safety**: Never format an existing VHDX container, report the actual detected volume filesystem (`ReFS` vs `NTFS`), and treat failed dismounts as errors.
- **Retention data safety**: Never delete an expired snapshot or its physical files if any promotion, verification, or catalog update fails; check catalog references before deleting any file or folder.

## Google Drive quota & rate-limit invariants

- Drive API quota is tied to the Google Cloud project (not Drive storage plans or Google AI Pro / Gemini subscriptions). Always label in-app API meters as **estimated / xBackup-observed**, since other clients using the same Cloud project share quota.
- Keep `About.Get` (`storageQuota`) distinct from API request quota, preserve HTTP-layer quota accounting and HTTP 403/429 backoff (`Retry-After` + truncated exponential backoff with jitter), never retry permanent auth/permission/404 errors as rate-limit errors, and never delete local or remote data for quota recovery.
- Verify official documentation before changing published quota constants (`1,000,000` units/min/project, `325,000` units/min/user/project):
  - https://developers.google.com/workspace/drive/api/guides/quotas
  - https://developers.google.com/workspace/drive/api/guides/handle-errors
  - https://console.cloud.google.com/apis/api/drive.googleapis.com/quotas

## Engineering practices
- Prefer incremental changes that preserve existing settings compatibility.
- Keep OAuth credentials and tokens out of logs and exception messages.
- Preserve resumable upload behavior and cancellation.
- Keep local backup and restore paths usable if Google Drive is disconnected or rate-limited.
- Validate build and tests after C# or XAML changes. Do not claim a code change is verified unless it has actually been built and tested.
- Update README.md when user-visible features, setup requirements, permissions, or data handling change.
