# xBackup Privacy and Data Handling

xBackup is a Windows desktop backup application. It can operate locally and can optionally connect to user-selected remote destinations.

## Local processing and storage
- Local Windows backups are written to the destination paths and VHDX containers configured by the user.
- Linux server backups transfer configured remote paths over SSH to the user's selected local backup destination.
- Application settings, the Google Drive local index, and OAuth token data are stored in the current Windows user's local application data directory, normally `%LOCALAPPDATA%\SmartBackupEngine\`.
- Protect this directory because it contains configuration and authentication material.

## Optional Google Drive integration
- Google Drive integration is optional and requires the user to configure an OAuth client and authorize a Google account.
- Only files and folders included by the user's enabled folder mappings and synchronization settings are intended to be synchronized.
- Depending on the selected sync mode, xBackup may upload local files, download remote changes, update remote files, or move remote items to trash when deletion synchronization is enabled.
- The integration currently requests Google's broad `drive` OAuth scope to support synchronization and management of selected Drive content.
- Google Drive content is transmitted to Google under the account the user authorizes. Google account storage and API usage are subject to Google's terms, policies, and project quotas.

## Telemetry
The project does not intentionally implement analytics or telemetry. Network activity required for configured SSH and Google Drive backup functions is expected. Users in sensitive environments should review the source code and third-party dependencies before use.

## User responsibilities
- Review folder mappings, exclusions, sync mode, conflict policy, and deletion settings before enabling unattended synchronization.
- Keep OAuth credentials and token data private.
- Do not publish logs, configuration files, databases, or backups if they contain personal information.
- Review the permissions requested during Google OAuth authorization.

## Third-party services
When Google Drive synchronization is enabled, Google's privacy policy and terms apply to data stored or processed by Google. When SSH backups are enabled, the configured server and network environment handle the remote connection.

This document describes the intended data flow of the current application and is not legal advice.
