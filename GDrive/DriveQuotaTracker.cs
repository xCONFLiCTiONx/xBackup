using System;
using System.Collections.Generic;
using System.Net.Http;

namespace xBackup.GDrive
{
    public enum DriveQuotaAlertLevel
    {
        Normal,
        Warning,
        Critical
    }

    public sealed record DriveRequestCostClassification(int Units, string OperationLabel, bool IsUnclassified);

    public sealed class DriveQuotaSnapshot
    {
        public int ObservedUnitsInWindow { get; init; }
        public int RequestsInWindow { get; init; }
        public int UnclassifiedRequestsInWindow { get; init; }
        public int UserLimitPerMinute { get; init; }
        public double UserUsagePercent { get; init; }
        public int ProjectLimitPerMinute { get; init; }
        public double ProjectUsagePercent { get; init; }
        public int WindowSecondsRemaining { get; init; }
        public DriveQuotaAlertLevel AlertLevel { get; init; }
        public DateTimeOffset? LastRateLimitUtc { get; init; }
        public int? LastRateLimitStatusCode { get; init; }
        public string? LastRateLimitReason { get; init; }
        public int? LastRateLimitRetryAfterSeconds { get; init; }
        public bool IsRateLimitPaused { get; init; }
        public DateTimeOffset? RateLimitPausedUntilUtc { get; init; }
    }

    /// <summary>
    /// Lightweight in-memory rolling 60-second estimator for xBackup-observed Google Drive API quota usage.
    /// Does not include quota consumed by other clients sharing the same Google Cloud project.
    /// </summary>
    public sealed class DriveQuotaTracker
    {
        private const int RollingWindowSeconds = 60;
        private const double HysteresisMarginPercent = 10.0;
        private const int ConservativeUnclassifiedUnits = 50;

        private readonly record struct QuotaEvent(DateTimeOffset Timestamp, int Units, bool IsUnclassified);

        private readonly object _lock = new();
        private readonly Queue<QuotaEvent> _events = new();
        private readonly GDriveSettings _settings;
        private readonly Func<DateTimeOffset> _utcNow;

        private int _totalUnitsInWindow;
        private int _unclassifiedInWindow;
        private bool _warningArmed = true;
        private bool _criticalArmed = true;

        private DateTimeOffset? _lastRateLimitUtc;
        private int? _lastRateLimitStatusCode;
        private string? _lastRateLimitReason;
        private int? _lastRateLimitRetryAfterSeconds;
        private DateTimeOffset? _rateLimitPausedUntilUtc;

        public event Action<DriveQuotaAlertLevel, DriveQuotaSnapshot, string>? OnThresholdAlert;

        public DriveQuotaTracker(GDriveSettings settings, Func<DateTimeOffset>? utcNowProvider = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public static DriveRequestCostClassification ClassifyRequest(HttpMethod method, Uri? uri)
        {
            if (uri == null)
                return new DriveRequestCostClassification(ConservativeUnclassifiedUnits, "unclassified", true);

            string path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            string query = uri.Query;
            bool isMediaGet = query.Contains("alt=media", StringComparison.OrdinalIgnoreCase);

            if (method == HttpMethod.Get)
            {
                if (path == "/drive/v3/files")
                    return new DriveRequestCostClassification(100, "files.list", false);

                if (path == "/drive/v3/changes")
                    return new DriveRequestCostClassification(100, "changes.list", false);

                if (path == "/drive/v3/changes/startpagetoken")
                    return new DriveRequestCostClassification(5, "changes.getStartPageToken", false);

                if (path == "/drive/v3/about")
                    return new DriveRequestCostClassification(5, "about.get", false);

                if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal) && path.EndsWith("/export", StringComparison.Ordinal))
                    return new DriveRequestCostClassification(200, "files.export", false);

                if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
                {
                    // Single-segment /drive/v3/files/{id}
                    string rest = path["/drive/v3/files/".Length..];
                    if (!rest.Contains('/'))
                    {
                        return new DriveRequestCostClassification(5, isMediaGet ? "files.get(media)" : "files.get", false);
                    }
                }
            }
            else if (method == HttpMethod.Post)
            {
                if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal) && path.EndsWith("/download", StringComparison.Ordinal))
                    return new DriveRequestCostClassification(200, "files.download", false);

                if (path == "/drive/v3/files" || path == "/upload/drive/v3/files")
                    return new DriveRequestCostClassification(50, "files.create", false);
            }
            else if (method == HttpMethod.Patch || method == HttpMethod.Put || method == HttpMethod.Delete)
            {
                if (path.StartsWith("/drive/v3/files", StringComparison.Ordinal) ||
                    path.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal))
                {
                    return new DriveRequestCostClassification(50, $"files.{method.Method.ToLowerInvariant()}", false);
                }
            }

            return new DriveRequestCostClassification(ConservativeUnclassifiedUnits, "unclassified", true);
        }

        public DriveQuotaSnapshot RecordRequest(HttpMethod method, Uri? uri)
        {
            var classification = ClassifyRequest(method, uri);
            DateTimeOffset now = _utcNow();
            DriveQuotaSnapshot snapshot;
            (DriveQuotaAlertLevel Level, string Message)? alertToRaise = null;

            lock (_lock)
            {
                PruneExpiredLocked(now);
                _events.Enqueue(new QuotaEvent(now, classification.Units, classification.IsUnclassified));
                _totalUnitsInWindow += classification.Units;
                if (classification.IsUnclassified)
                {
                    _unclassifiedInWindow++;
                }

                snapshot = BuildSnapshotLocked(now);
                alertToRaise = EvaluateAlertStateLocked(snapshot);
            }

            if (alertToRaise.HasValue)
            {
                OnThresholdAlert?.Invoke(alertToRaise.Value.Level, snapshot, alertToRaise.Value.Message);
            }

            return snapshot;
        }

        public void RecordRateLimitResponse(int statusCode, string reason, TimeSpan? retryAfter, DateTimeOffset? pausedUntilUtc = null)
        {
            DateTimeOffset now = _utcNow();
            lock (_lock)
            {
                PruneExpiredLocked(now);
                _lastRateLimitUtc = now;
                _lastRateLimitStatusCode = statusCode;
                _lastRateLimitReason = string.IsNullOrWhiteSpace(reason) ? "rateLimitExceeded" : reason;
                _lastRateLimitRetryAfterSeconds = retryAfter.HasValue
                    ? Math.Max(0, (int)Math.Ceiling(retryAfter.Value.TotalSeconds))
                    : null;
                if (pausedUntilUtc.HasValue)
                {
                    _rateLimitPausedUntilUtc = pausedUntilUtc;
                }
            }
        }

        public void ClearRateLimitPause()
        {
            lock (_lock)
            {
                _rateLimitPausedUntilUtc = null;
            }
        }

        public DriveQuotaSnapshot GetSnapshot()
        {
            DateTimeOffset now = _utcNow();
            lock (_lock)
            {
                PruneExpiredLocked(now);
                var snapshot = BuildSnapshotLocked(now);
                UpdateRearmLocked(snapshot);
                return snapshot;
            }
        }

        private void PruneExpiredLocked(DateTimeOffset now)
        {
            DateTimeOffset cutoff = now.AddSeconds(-RollingWindowSeconds);
            while (_events.Count > 0 && _events.Peek().Timestamp <= cutoff)
            {
                var removed = _events.Dequeue();
                _totalUnitsInWindow -= removed.Units;
                if (removed.IsUnclassified)
                {
                    _unclassifiedInWindow--;
                }
            }

            if (_events.Count == 0)
            {
                _totalUnitsInWindow = 0;
                _unclassifiedInWindow = 0;
                _warningArmed = true;
                _criticalArmed = true;
            }

            if (_rateLimitPausedUntilUtc.HasValue && now >= _rateLimitPausedUntilUtc.Value)
            {
                _rateLimitPausedUntilUtc = null;
            }
        }

        private DriveQuotaSnapshot BuildSnapshotLocked(DateTimeOffset now)
        {
            int userLimit = Math.Max(1, _settings.QuotaUserLimitPerMinute);
            int projectLimit = Math.Max(1, _settings.QuotaProjectLimitPerMinute);

            double userPct = _totalUnitsInWindow * 100.0 / userLimit;
            double projectPct = _totalUnitsInWindow * 100.0 / projectLimit;
            double maxPct = Math.Max(userPct, projectPct);

            int warnPct = Math.Clamp(_settings.QuotaWarningThresholdPercent, 1, 100);
            int critPct = Math.Clamp(_settings.QuotaCriticalThresholdPercent, warnPct, 100);

            DriveQuotaAlertLevel level = maxPct >= critPct
                ? DriveQuotaAlertLevel.Critical
                : maxPct >= warnPct
                    ? DriveQuotaAlertLevel.Warning
                    : DriveQuotaAlertLevel.Normal;

            int secRemaining = 0;
            if (_events.Count > 0)
            {
                TimeSpan rem = _events.Peek().Timestamp.AddSeconds(RollingWindowSeconds) - now;
                secRemaining = Math.Max(0, (int)Math.Ceiling(rem.TotalSeconds));
            }

            bool isPaused = _rateLimitPausedUntilUtc.HasValue && now < _rateLimitPausedUntilUtc.Value;

            return new DriveQuotaSnapshot
            {
                ObservedUnitsInWindow = _totalUnitsInWindow,
                RequestsInWindow = _events.Count,
                UnclassifiedRequestsInWindow = _unclassifiedInWindow,
                UserLimitPerMinute = userLimit,
                UserUsagePercent = userPct,
                ProjectLimitPerMinute = projectLimit,
                ProjectUsagePercent = projectPct,
                WindowSecondsRemaining = secRemaining,
                AlertLevel = level,
                LastRateLimitUtc = _lastRateLimitUtc,
                LastRateLimitStatusCode = _lastRateLimitStatusCode,
                LastRateLimitReason = _lastRateLimitReason,
                LastRateLimitRetryAfterSeconds = _lastRateLimitRetryAfterSeconds,
                IsRateLimitPaused = isPaused,
                RateLimitPausedUntilUtc = isPaused ? _rateLimitPausedUntilUtc : null
            };
        }

        private (DriveQuotaAlertLevel Level, string Message)? EvaluateAlertStateLocked(DriveQuotaSnapshot snapshot)
        {
            double maxPct = Math.Max(snapshot.UserUsagePercent, snapshot.ProjectUsagePercent);
            int warnPct = Math.Clamp(_settings.QuotaWarningThresholdPercent, 1, 100);
            int critPct = Math.Clamp(_settings.QuotaCriticalThresholdPercent, warnPct, 100);

            UpdateRearmLocked(snapshot);

            if (maxPct >= critPct && _criticalArmed)
            {
                _criticalArmed = false;
                _warningArmed = false;
                return (DriveQuotaAlertLevel.Critical,
                    $"Estimated xBackup-observed Drive API quota reached {maxPct:F1}% ({snapshot.ObservedUnitsInWindow:N0}/{snapshot.UserLimitPerMinute:N0} user units/min; {snapshot.WindowSecondsRemaining}s left in rolling window). Other apps on the same Cloud project share project quota.");
            }

            if (maxPct >= warnPct && _warningArmed)
            {
                _warningArmed = false;
                return (DriveQuotaAlertLevel.Warning,
                    $"Estimated xBackup-observed Drive API quota reached {maxPct:F1}% ({snapshot.ObservedUnitsInWindow:N0}/{snapshot.UserLimitPerMinute:N0} user units/min; {snapshot.WindowSecondsRemaining}s left in rolling window).");
            }

            return null;
        }

        private void UpdateRearmLocked(DriveQuotaSnapshot snapshot)
        {
            double maxPct = Math.Max(snapshot.UserUsagePercent, snapshot.ProjectUsagePercent);
            int warnPct = Math.Clamp(_settings.QuotaWarningThresholdPercent, 1, 100);
            int critPct = Math.Clamp(_settings.QuotaCriticalThresholdPercent, warnPct, 100);

            if (maxPct <= Math.Max(0, warnPct - HysteresisMarginPercent))
            {
                _warningArmed = true;
            }
            if (maxPct <= Math.Max(0, critPct - HysteresisMarginPercent))
            {
                _criticalArmed = true;
            }
        }
    }
}
