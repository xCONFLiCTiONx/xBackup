using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using xBackup.GDrive;
using Xunit;

namespace xBackup.Tests
{
    public sealed class DriveQuotaAndRateLimitTests
    {
        private sealed class FakeClock
        {
            public DateTimeOffset Now { get; set; } = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
            public void Advance(TimeSpan delta) => Now = Now.Add(delta);
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
            public int CallCount { get; private set; }

            public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                CallCount++;
                return _responder(request, cancellationToken);
            }
        }

        [Fact]
        public void CostClassification_MatchesPublishedMethodCostsAndMarksUnknownConservative()
        {
            Assert.Equal(5, DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/files/abc123?fields=id")).Units);
            Assert.Equal(5, DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/files/abc123?alt=media")).Units);
            Assert.Equal(100, DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/files?q=trashed%3Dfalse")).Units);
            Assert.Equal(100, DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/changes?pageToken=1")).Units);
            Assert.Equal(50, DriveQuotaTracker.ClassifyRequest(HttpMethod.Post, new Uri("https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable")).Units);
            Assert.Equal(50, DriveQuotaTracker.ClassifyRequest(HttpMethod.Patch, new Uri("https://www.googleapis.com/drive/v3/files/abc123")).Units);
            Assert.Equal(200, DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/files/abc123/export?mimeType=application/pdf")).Units);
            Assert.Equal(200, DriveQuotaTracker.ClassifyRequest(HttpMethod.Post, new Uri("https://www.googleapis.com/drive/v3/files/abc123/download")).Units);

            var unknown = DriveQuotaTracker.ClassifyRequest(HttpMethod.Get, new Uri("https://www.googleapis.com/drive/v3/permissions/something/unknown"));
            Assert.True(unknown.IsUnclassified);
            Assert.Equal(50, unknown.Units);
        }

        [Fact]
        public void RollingWindowAndHysteresisAlerts_FireOnceAndRearmAfterDropOrExpiry()
        {
            var clock = new FakeClock();
            var settings = new GDriveSettings
            {
                QuotaUserLimitPerMinute = 1000,
                QuotaProjectLimitPerMinute = 2000,
                QuotaWarningThresholdPercent = 80,
                QuotaCriticalThresholdPercent = 95
            };

            var tracker = new DriveQuotaTracker(settings, () => clock.Now);
            var alerts = new List<(DriveQuotaAlertLevel Level, string Msg)>();
            tracker.OnThresholdAlert += (lvl, _, msg) => alerts.Add((lvl, msg));

            var listUri = new Uri("https://www.googleapis.com/drive/v3/files"); // 100 units each

            // 8 requests -> 800/1000 = 80% -> Warning fires once
            for (int i = 0; i < 8; i++)
                tracker.RecordRequest(HttpMethod.Get, listUri);
            Assert.Single(alerts);
            Assert.Equal(DriveQuotaAlertLevel.Warning, alerts[0].Level);

            // 9th request -> 900/1000 = 90% -> must NOT repeat Warning
            tracker.RecordRequest(HttpMethod.Get, listUri);
            Assert.Single(alerts);

            // 10th request -> 1000/1000 = 100% -> Critical fires once
            tracker.RecordRequest(HttpMethod.Get, listUri);
            Assert.Equal(2, alerts.Count);
            Assert.Equal(DriveQuotaAlertLevel.Critical, alerts[1].Level);

            // 11th request -> must NOT repeat Critical
            tracker.RecordRequest(HttpMethod.Get, listUri);
            Assert.Equal(2, alerts.Count);

            // Advance 61s -> rolling window expires -> resets & re-arms
            clock.Advance(TimeSpan.FromSeconds(61));
            var snap = tracker.GetSnapshot();
            Assert.Equal(0, snap.ObservedUnitsInWindow);
            Assert.Equal(0, snap.WindowSecondsRemaining);

            for (int i = 0; i < 8; i++)
                tracker.RecordRequest(HttpMethod.Get, listUri);
            Assert.Equal(3, alerts.Count);
            Assert.Equal(DriveQuotaAlertLevel.Warning, alerts[2].Level);
        }

        [Fact]
        public async Task RateLimit403And429_AppliesExponentialBackoffAndRespectsRetryAfter()
        {
            var clock = new FakeClock();
            var settings = new GDriveSettings { QuotaUserLimitPerMinute = 325_000, QuotaProjectLimitPerMinute = 1_000_000 };
            var tracker = new DriveQuotaTracker(settings, () => clock.Now);

            var delays = new List<TimeSpan>();
            var warnings = new List<string>();
            int seq = 0;

            var stub = new StubHttpMessageHandler((_, _) =>
            {
                seq++;
                if (seq == 1)
                {
                    var r = new HttpResponseMessage((HttpStatusCode)403)
                    {
                        Content = new StringContent("{\"error\":{\"errors\":[{\"reason\":\"userRateLimitExceeded\"}]}}", Encoding.UTF8, "application/json")
                    };
                    return Task.FromResult(r);
                }
                if (seq == 2)
                {
                    var r = new HttpResponseMessage((HttpStatusCode)429);
                    r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                    return Task.FromResult(r);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"ok\"}") });
            });

            using var handler = new DriveQuotaHttpHandler(
                stub,
                tracker,
                onRateLimitWarning: w => warnings.Add(w),
                utcNowProvider: () => clock.Now,
                jitterProvider: () => 0.25,
                delayAsync: (d, _) => { delays.Add(d); clock.Advance(d); return Task.CompletedTask; },
                maxRetries: 6);

            using var client = new HttpClient(handler);
            var resp = await client.GetAsync("https://www.googleapis.com/drive/v3/files/abc123");

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(3, stub.CallCount);
            Assert.Equal(2, delays.Count);
            Assert.Equal(TimeSpan.FromSeconds(1.25), delays[0]); // 2^0 + 0.25 jitter
            Assert.Equal(TimeSpan.FromSeconds(7), delays[1]);    // Retry-After header honored
            Assert.Single(warnings);                              // Single warning per incident
            Assert.Equal(15, tracker.GetSnapshot().ObservedUnitsInWindow); // All 3 attempts counted (3 * 5)
        }

        [Fact]
        public async Task Permanent403And401And404_AreNotRetried()
        {
            foreach (var (code, body) in new[]
            {
                (HttpStatusCode.Unauthorized, "{\"error\":{\"errors\":[{\"reason\":\"authError\"}]}}"),
                (HttpStatusCode.Forbidden, "{\"error\":{\"errors\":[{\"reason\":\"insufficientPermissions\"}]}}"),
                (HttpStatusCode.NotFound, "{\"error\":{\"errors\":[{\"reason\":\"notFound\"}]}}")
            })
            {
                var tracker = new DriveQuotaTracker(new GDriveSettings());
                var stub = new StubHttpMessageHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

                using var handler = new DriveQuotaHttpHandler(stub, tracker, delayAsync: (_, _) => Task.CompletedTask);
                using var client = new HttpClient(handler);

                var resp = await client.GetAsync("https://www.googleapis.com/drive/v3/files/abc");
                Assert.Equal(code, resp.StatusCode);
                Assert.Equal(1, stub.CallCount);
            }
        }

        [Fact]
        public async Task ExhaustedRetries_ThrowsDriveRateLimitExhaustedExceptionAndMarksPaused()
        {
            var clock = new FakeClock();
            var tracker = new DriveQuotaTracker(new GDriveSettings(), () => clock.Now);
            var delays = new List<TimeSpan>();

            var stub = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)));

            using var handler = new DriveQuotaHttpHandler(
                stub,
                tracker,
                utcNowProvider: () => clock.Now,
                jitterProvider: () => 0.0,
                delayAsync: (d, _) => { delays.Add(d); clock.Advance(d); return Task.CompletedTask; },
                maxRetries: 6);

            using var client = new HttpClient(handler);

            await Assert.ThrowsAsync<DriveRateLimitExhaustedException>(() =>
                client.PostAsync("https://www.googleapis.com/upload/drive/v3/files", new StringContent("payload")));

            Assert.Equal(7, stub.CallCount); // 1 initial + 6 retries
            // Sequence: 1, 2, 4, 8, 16, 32
            Assert.Equal([1, 2, 4, 8, 16, 32], delays.ConvertAll(d => (int)d.TotalSeconds));
            Assert.True(tracker.GetSnapshot().IsRateLimitPaused);
        }

        [Fact]
        public async Task ConcurrentWorkers_ShareBackoffGateWithoutRetryStorm()
        {
            var clock = new FakeClock();
            var tracker = new DriveQuotaTracker(new GDriveSettings(), () => clock.Now);
            int calls = 0;

            var stub = new StubHttpMessageHandler((_, _) =>
            {
                int n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    var r = new HttpResponseMessage((HttpStatusCode)429);
                    r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                    return Task.FromResult(r);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });

            var observedSharedWaits = new List<TimeSpan>();
            using var handler = new DriveQuotaHttpHandler(
                stub,
                tracker,
                utcNowProvider: () => clock.Now,
                jitterProvider: () => 0.0,
                delayAsync: (d, _) =>
                {
                    lock (observedSharedWaits) observedSharedWaits.Add(d);
                    return Task.CompletedTask;
                },
                maxRetries: 3);

            using var client = new HttpClient(handler);

            // First request hits 429 and sets shared backoff for 10s
            var r1 = await client.GetAsync("https://www.googleapis.com/drive/v3/files/a");
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

            // A second concurrent request while clock has not advanced must observe the shared wait gate
            var r2 = await client.GetAsync("https://www.googleapis.com/drive/v3/files/b");
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            Assert.True(observedSharedWaits.Count >= 2);
            Assert.All(observedSharedWaits, w => Assert.Equal(TimeSpan.FromSeconds(10), w));
        }
    }
}
