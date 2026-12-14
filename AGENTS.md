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

## Local backup architecture and correctness

### Snapshot model
- The local engine is an incremental-forever, catalog-based point-in-time backup system. The first successful snapshot captures all selected files; later snapshots store new or changed file versions while the SQLite catalog maps each recovery point to the applicable versions.
- Do not turn daily snapshots into independent full copies or overwrite prior versions as a shortcut.
- A snapshot is not complete until its file operations and catalog updates have succeeded. Failed or interrupted snapshots must remain distinguishable from completed recovery points and must be safely recoverable or cleanable.
- Preserve source paths, relative backup paths, timestamps, sizes, hashes, change types, and snapshot associations consistently. Restore must use catalog relationships, not assumptions about folder names.
- Keep deleted-file tracking scoped to the user's selected backup roots and exclusions. A missing or inaccessible source root must never be interpreted as proof that all its files were deleted.

### Change detection
- Current fast-path detection compares file size and last-write timestamp. This is efficient but can miss content changes when a file is rewritten with the same size and timestamp.
- When changing change detection, provide a stronger verification mode or periodic source hashing so same-size/same-timestamp modifications can be detected. Make the performance cost clear; do not silently hash every large file on every daily run unless that behavior is explicitly selected.
- Keep backup-content SHA-256 hashes and use them for integrity verification and restore validation.
- A file can change while it is being copied. Where practical, capture source metadata before and after reading and reject/retry a copy if the source changed during the read. Never mark a partial or inconsistent copy as a valid completed version.
- Preserve temporary-file-then-rename behavior. Clean up abandoned temporary files without deleting a previously valid version.

### VHDX and filesystem behavior
- The local backup container is a VHDX file hosted on the user's existing filesystem; the mounted virtual volume is formatted ReFS when supported, with the documented NTFS fallback.
- Do not imply that the host drive itself must be ReFS. Do not assume the container is ReFS merely because creation was attempted; detect and report the actual formatted filesystem.
- Keep VHDX mount, expansion, verification, and dismount operations guarded and logged. A failed dismount must be reported as a failure, not treated as success.
- Avoid destructive formatting or initialization of an existing VHDX. Verify whether it is new and whether existing backup data must be preserved before any format operation.

### Retention and merge-forward consolidation
- Retention is intended to preserve the configured rolling window of completed point-in-time snapshots while reclaiming storage. Expired snapshots may contain the only physical copy of a file version still required by the oldest retained recovery point.
- Before deleting an expired snapshot, identify every file version still needed by retained snapshots and promote/move those files into a retained snapshot location. Update the catalog to match the verified physical location.
- **Data safety takes priority over reclaiming space.** If any required promotion, move, verification, or catalog update fails, do not delete the expired snapshot or its only remaining copy. Leave the old data intact, report the failure, and retry safely on a later run.
- Never swallow promotion/move exceptions and then continue deleting the source snapshot. Record the affected file/version and stop or safely roll back that retention unit.
- Make promotion crash-safe: use a staged destination (temporary name or equivalent), verify the destination exists and matches expected size/hash, update catalog references in a transaction or recoverable sequence, and only then remove the old copy when no remaining catalog entry references it.
- Keep catalog and filesystem changes recoverable after power loss, process termination, cancellation, or a full VHDX. Cleanup must be idempotent and must not remove data still referenced by any completed snapshot.
- Do not prune failed/running snapshots in a way that removes files referenced by completed snapshots. Check references before folder deletion.
- Define and test boundary behavior for the retention cutoff (exactly N days old, date/time and midnight transitions). Use a consistent time basis and avoid ambiguous local-time comparisons where possible.
- Retention must not leave the user with fewer than the intended recovery points merely because a consolidation step failed. Report retained snapshot count, expired count, promoted versions, reclaimed space when measurable, and failures.

### Required local backup validation
- Add automated tests for initial full backup, unchanged incremental run, modified/new/deleted files, excluded paths, missing source roots, locked files, interrupted/resumed backups, and same-size/same-timestamp content changes.
- Add retention tests with files that are unchanged across many snapshots, files modified at different intervals, deleted files, and files whose only stored version is in an expiring snapshot.
- Simulate failure and interruption during promotion, catalog update, folder deletion, and low-space conditions. Verify that every retained snapshot remains restorable and that no sole copy is deleted.
- Test restore from the oldest and newest retained snapshots after multiple consecutive retention cycles. Verify restored content hashes, not just file existence.
- Do not claim backup integrity or restore reliability based only on a successful backup run. Demonstrate successful restores and integrity checks.
- Keep tests deterministic and isolated from real user backup data and real VHDX volumes where possible; use temporary test directories and injectable filesystem/storage abstractions.

## Google Drive API quotas, accounting, and safeguards

### Published baseline quotas
Drive API quota is assigned to the Google Cloud project used by the OAuth client. It is independent of Google AI Pro / Gemini subscriptions and independent of Drive storage capacity.

Current published Drive API limits:
- 1,000,000 quota units per minute per project.
- 325,000 quota units per minute per user per project.
- 1 TiB daily project egress is documented but is not currently enforced.
- No fixed daily REST request-count limit while per-minute quotas are respected.

Common method costs:
- Read methods, including `files.get` without media: 5 units.
- List methods, including `files.list` and `changes.list`: 100 units.
- Edit methods, including file create/update/trash: 50 units.
- `files.get` with `alt=media`: 5 units.
- `files.download` and export methods: 200 units.

These values can change. Verify the official documentation before changing constants or presenting them as guaranteed limits:
- https://developers.google.com/workspace/drive/api/guides/quotas
- https://developers.google.com/workspace/drive/api/guides/handle-errors
- https://console.cloud.google.com/apis/api/drive.googleapis.com/quotas

### Storage quota vs API quota
- `About.Get` with `storageQuota(limit, usage)` reports Drive storage consumption/capacity. It does **not** report API quota consumption.
- The normal Drive API does not expose a complete authoritative live per-minute quota counter for the Cloud project.
- Any in-app meter based on observed xBackup requests must be labelled **estimated / xBackup-observed**. It cannot include calls made by other applications or users of the same Cloud project.
- Never imply that Gemini Pro, Google AI Pro, or a larger Drive storage plan increases API request quota.

### Required design for API usage insight
When implementing or modifying quota insight:
1. Account for requests at the HTTP layer where possible, so all Drive API methods and retry attempts are included. Avoid scattered manual counters that miss new methods.
2. Classify request costs by HTTP method and Drive API endpoint using Google's current method-cost table. Treat unknown endpoints conservatively and surface them as unclassified rather than silently assigning zero.
3. Maintain a rolling 60-second estimate for both per-user and per-project usage. The rolling window is the primary rate-limit signal.
4. Make thresholds configurable, with sensible defaults at 80% warning and 95% critical of the published per-user/per-project limits.
5. Alert once when a threshold is crossed. Do not repeat the warning on every poll or request. Re-arm only after usage falls below the threshold with hysteresis or the relevant rolling window has cleared.
6. Clearly distinguish local estimates from authoritative Cloud Console metrics. Explain that other clients using the same project can consume shared project quota.
7. Show observed units, configured baseline, percentage, rolling-window time remaining, and last rate-limit response in the UI/logs where practical.
8. Keep the meter lightweight: in-memory rolling counters are sufficient for a live minute; avoid frequent disk writes.

### Required rate-limit failsafes
- Handle HTTP 403 rate-limit reasons (especially `userRateLimitExceeded`) and HTTP 429.
- Use truncated exponential backoff with jitter. A suitable starting sequence is approximately 1, 2, 4, 8, 16, 32 seconds, capped at 64 seconds, with bounded retries and cancellation support.
- Respect a valid `Retry-After` header when present.
- Do not retry permanent authorization, permission, invalid-request, or missing-file errors as quota errors.
- Prevent concurrent workers from creating a retry storm. Preserve the existing sync gate and cancellation behavior.
- If retries are exhausted, pause/defer the affected remote operation and report a clear warning; do not spin indefinitely or silently drop queued work.
- Do not automatically delete remote or local backup data as a quota-recovery action.
- Ensure retries are idempotent or safely resumable, especially for uploads and mutations.
- Log a single actionable warning per rate-limit incident rather than flooding the log.

## Engineering practices
- Prefer incremental changes that preserve existing settings compatibility.
- Keep OAuth credentials and tokens out of logs and exception messages.
- Preserve resumable upload behavior and cancellation.
- Keep local backup and restore paths usable if Google Drive is disconnected or rate-limited.
- Validate build and tests after C# or XAML changes. Do not claim a code change is verified unless it has actually been built and tested.
- Update README.md when user-visible features, setup requirements, permissions, or data handling change.
