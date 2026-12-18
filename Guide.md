# xBackup Setup Guide

This guide takes you from a fresh Windows installation to a working xBackup setup. It covers local backups first, then optional Linux server backups (including an Ubuntu home server), and optional Google Drive offsite synchronization.

- Project: https://github.com/xCONFLiCTiONx/xBackup
- Releases: https://github.com/xCONFLiCTiONx/xBackup/releases
- .NET 8: https://dotnet.microsoft.com/en-us/download/dotnet/8.0
- Git for Windows: https://git-scm.com/download/win
- Inno Setup 6 (only needed to build the installer): https://jrsoftware.org/isinfo.php
- Google Drive API: https://developers.google.com/drive/api/guides/about-sdk
- Google Cloud Console: https://console.cloud.google.com/

## 1. What you need

**Required for normal Windows use**
- Windows 10/11, 64-bit.
- Administrator access when creating, mounting, or managing VHDX backup containers.
- The .NET 8 Windows Desktop Runtime unless you use a self-contained release.
- A separate backup destination with enough free space. Do not use the same physical drive as the only copy of the data being protected.

**Optional features**
- Linux server backup: a reachable Linux host, SSH enabled, an SSH key, and a Windows backup destination for the server VHDX.
- Google Drive: your own Google Cloud project, Drive API enabled, Desktop OAuth client credentials, and a Google account you choose to authorize.

The three destinations are independent. Local backups do not require Google Drive or a server.

## 2. Install Git and clone the repository

Open PowerShell in the directory where you keep source projects:

```powershell
git --version
git clone https://github.com/xCONFLiCTiONx/xBackup.git
Set-Location .\xBackup
```

If Git is not installed, install it from https://git-scm.com/download/win and reopen PowerShell.

You can also download a ZIP from the repository's **Code** menu, but cloning with Git makes future updates easier.

## 3. Install or build xBackup

### Option A — Install a published release

1. Open the [xBackup Releases](https://github.com/xCONFLiCTiONx/xBackup/releases) page.
2. Download the installer asset attached to the latest stable release.
3. Check the release notes and verify the publisher/signature where provided.
4. Run the installer and follow its prompts.
5. Launch xBackup from the Start menu.

If Windows reports that the required .NET Desktop Runtime is missing, install the .NET 8 Desktop Runtime from Microsoft's official download page linked above, then launch xBackup again.

### Option B — Build from source

Install the .NET 8 SDK, then from the cloned repository run:

```powershell
dotnet --info
.\.build.ps1
```

The Release build is deployed to the current Windows user's local application programs directory. To run the application after building:

```powershell
.\.build.ps1 -Run
```

To create a self-contained single-file Windows x64 publish:

```powershell
.\.build.ps1 -Publish -SingleFile
```

To build the installer from source, install Inno Setup 6 first, then run:

```powershell
.\.build-Installer.ps1
```

Run the automated tests with:

```powershell
dotnet test xBackup.slnx -c Release
```

## 4. Configure your first local backup

1. Open xBackup.
2. Choose a destination on a separate physical disk where possible. An external USB drive is suitable if it is connected whenever scheduled backups run.
3. Create or select a backup container and choose a size appropriate for the data and retention period.
4. Select the folders you actually want to protect.
5. Review exclusions. Excluding caches and rebuildable output can save space, but do not exclude data you cannot recreate.
6. Review snapshot/retention settings before enabling automation.
7. Run the first backup manually.
8. Confirm the run completed and inspect its log/status.
9. Test restoring a small, non-critical file to a separate test folder.

xBackup uses VHDX containers for versioned local snapshots. The filesystem available for the container depends on the Windows edition, storage configuration, and system support. ReFS is preferred for the intended workflow; the application detects and reports the filesystem actually created and can fall back to NTFS. Do not assume that a drive is ReFS simply because the container is VHDX.

**Important:** A backup is not proven until a restore has been tested. Keep at least one additional copy disconnected or otherwise protected from the machine being backed up.

## 5. Optional: back up an Ubuntu server or xServer

This feature copies selected Linux paths over SSH into a separate VHDX container stored on the Windows PC. It is not a backup that lives only on the server being backed up.

### Prepare the Linux host

On a supported Ubuntu host, update packages and install SSH:

```bash
sudo apt update
sudo apt full-upgrade
sudo apt install openssh-server
sudo systemctl enable --now ssh
sudo systemctl status ssh
```

Use a dedicated Linux account for backup access rather than enabling direct root SSH login. Confirm that the account can read the paths you intend to back up.

The current xBackup server connection test also checks for non-interactive sudo access, and server metadata capture may require elevated read access. Review the current server-backup implementation and decide whether the required privilege is acceptable in your environment. Do not blindly grant unrestricted passwordless sudo to an account on an internet-exposed machine. If you cannot safely provide the required access, leave server backup disabled and use another reviewed backup method.

Keep SSH restricted to your trusted network or a private authenticated access path. Do not open SSH to the entire internet just to make this feature work.

### Create an SSH key on Windows

In PowerShell:

```powershell
ssh-keygen -t ed25519 -a 64
```

Accept the default key location or choose a secure location. Use a passphrase. Copy the contents of the public key file (the file ending in `.pub`) to the Linux account's `~/.ssh/authorized_keys`. Never copy or share the private key.

Test the connection:

```powershell
ssh BACKUP_USER@SERVER_ADDRESS
```

Replace both values with your own Linux username and a hostname/IP reachable from your trusted network. If SSH uses a non-default port, specify it with `-p PORT`.

### Configure xBackup

1. Open the server-backup configuration in xBackup.
2. Enable the server destination.
3. Enter the Linux host, SSH username, and SSH port.
4. Choose a local Windows destination for the server VHDX.
5. Choose a container size and review the remote include paths.
6. Review exclusions and the mirror-deletions setting carefully.
7. Test the SSH connection before starting a backup.
8. Run the first backup manually and review the report.

The default path list is broad and may include sensitive system configuration and user data. Customize it to your needs. If mirror deletions are enabled, files removed from the source can also be removed from the local server clone on a later run. Keep separate recovery copies if you need historical recovery from deletions.

For an xServer host, include only the service/configuration/data directories needed for disaster recovery. Do not assume that copying a live database directory alone creates a consistent application backup; use the application's documented export or database backup procedure where required.

## 6. Optional: configure Google Drive offsite synchronization

Google Drive integration is opt-in. It sends only the folders you map, according to the selected sync mode and conflict/deletion settings.

### Create your own OAuth client

1. Open the [Google Cloud Console](https://console.cloud.google.com/).
2. Create a project that you control.
3. Enable the [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com).
4. Configure the OAuth consent screen and the test/production audience appropriate for your account.
5. Create an OAuth client ID with application type **Desktop app**.
6. Download the client credentials JSON file.
7. Keep that file private. Do not add it to the repository, a public issue, a screenshot, or a shared folder.
8. Follow the in-app Google Drive setup and select the credentials file when requested.
9. Complete Google's authorization flow using the account where you want the backups stored.

xBackup currently requests Google's broad `drive` scope to support synchronization and management of selected Drive content. Read Google's consent screen carefully before authorizing. Google Drive storage capacity and API request quotas are separate; a paid Gemini/AI subscription does not increase Drive API quota.

### Configure synchronization safely

1. Start with one small test folder.
2. Choose upload-only or two-way synchronization deliberately.
3. Review conflict behavior and exclusions.
4. Leave deletion synchronization disabled until you understand its effect.
5. Run a manual sync and inspect the result in Google Drive.
6. Test a restore/download before adding more folders.

OAuth settings, tokens, and the local Drive index are stored in the current Windows user's local application data. Protect that Windows account and do not copy the token store into Git or an unencrypted shared folder.

## 7. Moving to a new computer

1. Install xBackup on the new Windows PC.
2. Reconnect the external disk containing the local VHDX containers, if applicable.
3. Keep the old computer and its data intact until the new installation can see the backup destination and a test restore succeeds.
4. Re-enter server connection details and install/authorize the SSH key for the new Windows user. Private SSH keys are not transferred by cloning the repository.
5. Reconfigure Google OAuth on the new PC if needed. Do not copy secrets into the repository.
6. Recheck all source folders, exclusions, sync modes, retention, and destination paths.
7. Run and verify a new backup.

The repository contains application code, not your backup data, OAuth tokens, SSH keys, or personal settings.

## 8. Privacy and troubleshooting

- Review [PRIVACY.md](PRIVACY.md) before enabling remote destinations.
- Local backup data remains in the destinations you choose.
- SSH transfers go to the Linux host and Windows destination you configure.
- Google Drive transfers go to the Google account you authorize.
- No private account, host, path, or credential is supplied by this guide.
- Never publish logs or screenshots until you have checked them for usernames, hostnames, file paths, and personal data.
- If a VHDX cannot be mounted, check Windows edition/filesystem support, free disk space, permissions, and whether the container is already mounted.
- If SSH fails, verify host reachability, SSH service state, port, public-key installation, account permissions, and the non-interactive sudo requirement.
- If Drive authorization fails, check that the Drive API is enabled, the OAuth client is a Desktop app, the consent configuration allows your account, and the system clock is correct.

For issues, open a [GitHub issue](https://github.com/xCONFLiCTiONx/xBackup/issues) and remove private information from logs before attaching them.
