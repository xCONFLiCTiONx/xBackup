using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Http;

namespace xBackup.GDrive
{
    public sealed class DriveRateLimitExhaustedException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string Reason { get; }
        public TimeSpan? RetryAfter { get; }
        public int Attempts { get; }

        public DriveRateLimitExhaustedException(HttpStatusCode statusCode, string reason, TimeSpan? retryAfter, int attempts, string message)
            : base(message)
        {
            StatusCode = statusCode;
            Reason = reason;
            RetryAfter = retryAfter;
            Attempts = attempts;
        }
    }

    /// <summary>
    /// HTTP-layer interceptor that accounts every Drive API request & retry in <see cref="DriveQuotaTracker"/>,
    /// enforces shared backoff coordination across concurrent workers, and applies truncated exponential backoff
    /// with jitter (plus Retry-After support) on HTTP 429 and retriable HTTP 403 rate-limit responses.
    /// </summary>
    public sealed class DriveQuotaHttpHandler : DelegatingHandler
    {
        private const int MaxBufferedRetryBytes = 32 * 1024 * 1024;
        private static readonly HashSet<string> Retriable403Reasons = new(StringComparer.OrdinalIgnoreCase)
        {
            "userRateLimitExceeded",
            "rateLimitExceeded",
            "sharingRateLimitExceeded"
        };

        private readonly DriveQuotaTracker _tracker;
        private readonly Action<string>? _onRateLimitWarning;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly Func<double> _jitterProvider;
        private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
        private readonly int _maxRetries;

        private readonly object _backoffLock = new();
        private DateTimeOffset _sharedBackoffUntilUtc = DateTimeOffset.MinValue;

        public DriveQuotaHttpHandler(
            HttpMessageHandler innerHandler,
            DriveQuotaTracker tracker,
            Action<string>? onRateLimitWarning = null,
            Func<DateTimeOffset>? utcNowProvider = null,
            Func<double>? jitterProvider = null,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
            int maxRetries = 6)
            : base(innerHandler)
        {
            _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
            _onRateLimitWarning = onRateLimitWarning;
            _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            _jitterProvider = jitterProvider ?? (() => Random.Shared.NextDouble());
            _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
            _maxRetries = Math.Max(0, maxRetries);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[]? bufferedBody = null;
            HttpContentHeaders? contentHeaders = null;
            bool canCloneBody = true;

            if (request.Content != null)
            {
                long? len = request.Content.Headers.ContentLength;
                if (!len.HasValue || len.Value <= MaxBufferedRetryBytes)
                {
                    bufferedBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    contentHeaders = request.Content.Headers;
                }
                else
                {
                    canCloneBody = false;
                }
            }

            bool loggedIncidentWarning = false;

            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TimeSpan sharedWait = GetRemainingSharedBackoff();
                if (sharedWait > TimeSpan.Zero)
                {
                    await _delayAsync(sharedWait, cancellationToken).ConfigureAwait(false);
                }

                HttpRequestMessage attemptReq = (attempt == 0 && !canCloneBody)
                    ? request
                    : CloneRequest(request, bufferedBody, contentHeaders);

                _tracker.RecordRequest(attemptReq.Method, attemptReq.RequestUri);

                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(attemptReq, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (!ReferenceEquals(attemptReq, request))
                    {
                        attemptReq.Dispose();
                    }
                }

                var (isRateLimit, reason) = await InspectRateLimitResponseAsync(response, cancellationToken).ConfigureAwait(false);
                if (!isRateLimit)
                {
                    return response;
                }

                TimeSpan? retryAfter = ParseRetryAfter(response, _utcNow());
                TimeSpan delay = ComputeBackoffDelay(attempt, retryAfter);
                DateTimeOffset now = _utcNow();
                DateTimeOffset backoffUntil = now + delay;

                UpdateSharedBackoff(backoffUntil);

                if (attempt >= _maxRetries || !canCloneBody)
                {
                    _tracker.RecordRateLimitResponse((int)response.StatusCode, reason, retryAfter, backoffUntil);
                    string exhaustedMsg =
                        $"Google Drive API rate limit ({(int)response.StatusCode} {reason}) persisted after {attempt + 1} attempt(s); deferring remote operation.";
                    if (!loggedIncidentWarning)
                    {
                        _onRateLimitWarning?.Invoke(exhaustedMsg);
                    }
                    HttpStatusCode statusCode = response.StatusCode;
                    response.Dispose();
                    throw new DriveRateLimitExhaustedException(statusCode, reason, retryAfter ?? delay, attempt + 1, exhaustedMsg);
                }

                _tracker.RecordRateLimitResponse((int)response.StatusCode, reason, retryAfter);
                if (!loggedIncidentWarning)
                {
                    loggedIncidentWarning = true;
                    _onRateLimitWarning?.Invoke(
                        $"Google Drive API rate limit hit ({(int)response.StatusCode} {reason}). Backing off {delay.TotalSeconds:F1}s before retrying.");
                }

                response.Dispose();
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        private TimeSpan GetRemainingSharedBackoff()
        {
            DateTimeOffset now = _utcNow();
            lock (_backoffLock)
            {
                return _sharedBackoffUntilUtc > now ? _sharedBackoffUntilUtc - now : TimeSpan.Zero;
            }
        }

        private void UpdateSharedBackoff(DateTimeOffset candidateUntilUtc)
        {
            lock (_backoffLock)
            {
                if (candidateUntilUtc > _sharedBackoffUntilUtc)
                {
                    _sharedBackoffUntilUtc = candidateUntilUtc;
                }
            }
        }

        private TimeSpan ComputeBackoffDelay(int attempt, TimeSpan? retryAfter)
        {
            if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
            {
                return retryAfter.Value;
            }

            // Truncated exponential backoff: 1, 2, 4, 8, 16, 32s capped at 64s + [0, 1)s jitter
            double baseSeconds = Math.Min(64.0, Math.Pow(2, attempt));
            double jitter = Math.Clamp(_jitterProvider(), 0.0, 1.0);
            return TimeSpan.FromSeconds(baseSeconds + jitter);
        }

        private static TimeSpan? ParseRetryAfter(HttpResponseMessage response, DateTimeOffset now)
        {
            RetryConditionHeaderValue? ra = response.Headers.RetryAfter;
            if (ra == null) return null;

            if (ra.Delta.HasValue && ra.Delta.Value > TimeSpan.Zero)
                return ra.Delta.Value;

            if (ra.Date.HasValue)
            {
                TimeSpan delta = ra.Date.Value - now;
                if (delta > TimeSpan.Zero)
                    return delta;
            }

            return null;
        }

        private static async Task<(bool IsRateLimit, string Reason)> InspectRateLimitResponseAsync(
            HttpResponseMessage response,
            CancellationToken ct)
        {
            int code = (int)response.StatusCode;
            if (code != 429 && code != 403)
                return (false, string.Empty);

            string? body = null;
            if (response.Content != null)
            {
                try
                {
                    body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }
                catch { }
            }

            string reason = TryExtractErrorReason(body, out string? message);

            if (code == 429)
            {
                return (true, string.IsNullOrWhiteSpace(reason) ? "rateLimitExceeded" : reason);
            }

            // HTTP 403: ONLY retry rate-limit reasons, NEVER permissions/auth/forbidden errors
            if (Retriable403Reasons.Contains(reason))
            {
                return (true, reason);
            }

            if (string.Equals(reason, "quotaExceeded", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(message) &&
                (message.Contains("rate", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("minute", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("queries", StringComparison.OrdinalIgnoreCase)))
            {
                return (true, reason);
            }

            return (false, reason);
        }

        private static string TryExtractErrorReason(string? jsonBody, out string? message)
        {
            message = null;
            if (string.IsNullOrWhiteSpace(jsonBody)) return string.Empty;

            try
            {
                using var doc = JsonDocument.Parse(jsonBody);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String)
                    {
                        message = msgEl.GetString();
                    }

                    if (err.TryGetProperty("errors", out var errorsEl) &&
                        errorsEl.ValueKind == JsonValueKind.Array &&
                        errorsEl.GetArrayLength() > 0)
                    {
                        var first = errorsEl[0];
                        if (first.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String)
                        {
                            return reasonEl.GetString() ?? string.Empty;
                        }
                    }

                    if (err.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String)
                    {
                        return statusEl.GetString() ?? string.Empty;
                    }
                }
            }
            catch { }

            return string.Empty;
        }

        private static HttpRequestMessage CloneRequest(
            HttpRequestMessage source,
            byte[]? bufferedBody,
            HttpContentHeaders? sourceContentHeaders)
        {
            var clone = new HttpRequestMessage(source.Method, source.RequestUri)
            {
                Version = source.Version,
                VersionPolicy = source.VersionPolicy
            };

            foreach (var header in source.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var opt in source.Options)
            {
                clone.Options.TryAdd(opt.Key, opt.Value);
            }

            if (bufferedBody != null)
            {
                var content = new ByteArrayContent(bufferedBody);
                if (sourceContentHeaders != null)
                {
                    foreach (var header in sourceContentHeaders)
                    {
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }
                clone.Content = content;
            }

            return clone;
        }
    }

    public sealed class DriveQuotaHttpClientFactory : HttpClientFactory
    {
        private readonly DriveQuotaTracker _tracker;
        private readonly Action<string>? _onRateLimitWarning;

        public DriveQuotaHttpClientFactory(DriveQuotaTracker tracker, Action<string>? onRateLimitWarning = null)
        {
            _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
            _onRateLimitWarning = onRateLimitWarning;
        }

        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args)
        {
            HttpMessageHandler baseHandler = base.CreateHandler(args);
            return new DriveQuotaHttpHandler(baseHandler, _tracker, _onRateLimitWarning);
        }
    }
}
