# Global Gemini Instructions

Load and follow my complete private global instructions:

@%USERPROFILE%/.gemini/GEMINI.md

# xBackup â€” Agent Instructions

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

## Engineering practices
- Prefer incremental changes that preserve existing settings compatibility.
- Keep OAuth credentials and tokens out of logs and exception messages.
- Preserve resumable upload behavior and cancellation.
- Keep local backup and restore paths usable if Google Drive is disconnected or rate-limited.
- Validate build and tests after C# or XAML changes. Do not claim a code change is verified unless it has actually been built and tested.
- Update README.md when user-visible features, setup requirements, permissions, or data handling change.

