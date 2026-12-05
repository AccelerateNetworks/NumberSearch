using Flurl.Http;

using Microsoft.EntityFrameworkCore;

using Models;

using Prometheus;

using Serilog;

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Models
{
    /// <summary>
    /// A number whose texts are copied to the call tracking service. Kept apart from ClientRegistration because
    /// RegisterClientAsync and RemoveClientRegistrationAsync replace and delete that row.
    /// </summary>
    public class CallTrackingTapNumber
    {
        [Key]
        public Guid CallTrackingTapNumberId { get; set; } = Guid.NewGuid();
        // The 10 digit dialed number, the same form as ClientRegistration.AsDialed.
        [DataType(DataType.PhoneNumber)]
        public string AsDialed { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public DateTime DateUpdatedUTC { get; set; } = DateTime.UtcNow;
    }

    public enum CallTrackingTapStatus { Pending, Delivered, Failed, Expired };

    /// <summary>
    /// A copy of a text waiting to be posted to the call tracking service. Payload is the exact JSON body that is
    /// signed and sent, so a retry sends the same bytes.
    /// </summary>
    public class CallTrackingTapOutboxItem
    {
        [Key]
        public Guid CallTrackingTapOutboxItemId { get; set; } = Guid.NewGuid();
        // ForwardedMessage.Id for inbound texts, MessageRecord.Id for outbound texts. Unique.
        public Guid MessageId { get; set; }
        public string AsDialed { get; set; } = string.Empty;
        public string Payload { get; set; } = string.Empty;
        public CallTrackingTapStatus Status { get; set; } = CallTrackingTapStatus.Pending;
        public int Attempts { get; set; }
        public DateTime DateCreatedUTC { get; set; } = DateTime.UtcNow;
        public DateTime NextAttemptUTC { get; set; } = DateTime.UtcNow;
        public DateTime? DateDeliveredUTC { get; set; }
        public string LastError { get; set; } = string.Empty;
    }

    /// <summary>
    /// The JSON sent to the call tracking service: the ForwardedMessage shape without MediaURLs and without a
    /// ClientSecret property, so the customer's secret cannot end up in a copy.
    /// </summary>
    public class CallTrackingTapMessage
    {
        public Guid Id { get; set; }
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        public string[] AdditionalRecipients { get; set; } = [];
        public string Content { get; set; } = string.Empty;
        public MessageType MessageType { get; set; }
        public MessageSource MessageSource { get; set; }
        public DateTime DateReceivedUTC { get; set; }
    }

    public class CallTrackingTapSettings
    {
        // Pending copies older than this are marked Expired and never sent.
        public int MaxAgeHours { get; set; } = 72;
        // Retry waits start here and double after each failure, up to MaxDelaySeconds.
        public int BaseDelaySeconds { get; set; } = 10;
        public int MaxDelaySeconds { get; set; } = 900;
        public int BatchSize { get; set; } = 50;
        public int PollSeconds { get; set; } = 10;
        public int RequestTimeoutSeconds { get; set; } = 15;
        // Retention pruning runs this often, not on every pass.
        public int PruneMinutes { get; set; } = 10;
    }

    public static class CallTrackingTap
    {
        public static readonly JsonSerializerOptions PayloadJson = new() { Converters = { new JsonStringEnumConverter() } };

        public static readonly Gauge Configured = Metrics.CreateGauge("calltracking_tap_configured",
            "1 when the call tracking tap URL and secret are set.");
        public static readonly Gauge Pending = Metrics.CreateGauge("calltracking_tap_outbox_pending",
            "Text copies waiting to be delivered to the call tracking service.");
        public static readonly Gauge OldestPendingAge = Metrics.CreateGauge("calltracking_tap_outbox_oldest_pending_age_seconds",
            "Age of the oldest text copy still waiting, 0 when none are waiting.");
        public static readonly Gauge ConsecutiveFailures = Metrics.CreateGauge("calltracking_tap_endpoint_consecutive_failures",
            "Failed delivery attempts to the endpoint since its last success.", "endpoint");
        public static readonly Gauge LastSuccess = Metrics.CreateGauge("calltracking_tap_endpoint_last_success_timestamp_seconds",
            "Unix time of the last successful delivery to the endpoint.", "endpoint");
        public static readonly Gauge WorkerLastRun = Metrics.CreateGauge("calltracking_tap_worker_last_run_timestamp_seconds",
            "Unix time the delivery worker last finished a pass.");
        public static readonly Gauge Overdue = Metrics.CreateGauge("calltracking_tap_outbox_overdue_seconds",
            "Seconds since the worker last tried a due copy while copies are waiting outside a backoff window, 0 when none are waiting.");
        public static readonly Counter Enqueued = Metrics.CreateCounter("calltracking_tap_enqueued_total",
            "Text copies queued for the call tracking service.");
        public static readonly Counter Delivered = Metrics.CreateCounter("calltracking_tap_delivered_total",
            "Text copies the call tracking service accepted.", "endpoint");
        public static readonly Counter AttemptFailures = Metrics.CreateCounter("calltracking_tap_attempt_failures_total",
            "Delivery attempts that failed and will be retried.", "endpoint");
        public static readonly Counter Failed = Metrics.CreateCounter("calltracking_tap_failed_total",
            "Text copies the call tracking service rejected as invalid (not retried).", "endpoint");
        public static readonly Counter Expired = Metrics.CreateCounter("calltracking_tap_expired_total",
            "Text copies dropped because they were still undelivered after MaxAgeHours.");

        public static bool IsAllowedEndpointUrl(string? url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

        public static bool IsConfigured(AppSettings appSettings)
            => IsAllowedEndpointUrl(appSettings.ConnectionStrings.CallTrackingTapURL)
            && !string.IsNullOrWhiteSpace(appSettings.ConnectionStrings.CallTrackingTapSecret);

        /// <summary>
        /// Metric label for an endpoint: its host only, never the path or query.
        /// </summary>
        public static string EndpointLabel(string url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : "invalid";

        /// <summary>
        /// Hex HMAC-SHA256 over "{timestamp}\n{METHOD}\n{path}\n" followed by the body, keyed with the UTF-8 bytes of
        /// the shared secret. The path is the URL path without the query (/v1/ingest/texts). Binding method and path
        /// stops a copy signed for this endpoint from being replayed against another. The same scheme as the call
        /// tracking service (calltrack/poller.py sign()). An empty secret is refused.
        /// </summary>
        public static string Sign(string secret, string method, string path, long timestamp, byte[] body)
        {
            if (string.IsNullOrEmpty(secret))
            {
                throw new ArgumentException("The call tracking tap secret is empty.", nameof(secret));
            }
            byte[] prefix = Encoding.UTF8.GetBytes($"{timestamp}\n{method.ToUpperInvariant()}\n{path}\n");
            byte[] data = new byte[prefix.Length + body.Length];
            prefix.CopyTo(data, 0);
            body.CopyTo(data, prefix.Length);
            return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data));
        }

        /// <summary>
        /// Wait before the next attempt after <paramref name="failures"/> consecutive failures (1 or more). The base
        /// delay doubles each time up to the cap, then jitter (0..1) picks a point between half and all of it.
        /// </summary>
        public static TimeSpan Backoff(int failures, double jitter, CallTrackingTapSettings settings)
        {
            double full = Math.Min(settings.MaxDelaySeconds, settings.BaseDelaySeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 30)));
            return TimeSpan.FromSeconds(full / 2 + full / 2 * Math.Clamp(jitter, 0, 1));
        }

        public static async Task<Microsoft.AspNetCore.Http.HttpResults.Results<Microsoft.AspNetCore.Http.HttpResults.Ok<CallTrackingTapNumber>, Microsoft.AspNetCore.Http.HttpResults.BadRequest<string>>>
            SetTapAsync(string asDialed, bool enabled, MessagingContext db)
        {
            if (!PhoneNumbersNA.PhoneNumber.TryParse(asDialed, out var number) || string.IsNullOrWhiteSpace(number.DialedNumber))
            {
                return TypedResults.BadRequest($"{asDialed} could not be parsed as a valid NANP (North American Numbering Plan) number.");
            }

            var tap = await db.CallTrackingTaps.FirstOrDefaultAsync(x => x.AsDialed == number.DialedNumber);
            if (tap is null)
            {
                tap = new CallTrackingTapNumber { AsDialed = number.DialedNumber };
                db.CallTrackingTaps.Add(tap);
            }
            tap.Enabled = enabled;
            tap.DateUpdatedUTC = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return TypedResults.Ok(tap);
        }

        public static async Task<Microsoft.AspNetCore.Http.HttpResults.Ok<CallTrackingTapNumber[]>> AllTapsAsync(MessagingContext db)
            => TypedResults.Ok(await db.CallTrackingTaps.AsNoTracking().OrderBy(x => x.AsDialed).ToArrayAsync());

        /// <summary>
        /// The test text TestClientAsync sends from a number to itself. Never copied in either direction.
        /// </summary>
        public static bool IsVerificationTestMessage(string asDialed, string? content)
            => content == $"This is a test by Accelerate Networks to verify that {asDialed} is working correctly.";

        private static readonly Regex AuthKeyParameter = new(@"(authkey\s*[=:]\s*""?)[^&""\s,}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        /// <summary>
        /// Last line of defence for carrier credentials: a vendor JSON object (the FirstPoint MMS description carries
        /// its authkey) is never copied as content, and any authkey parameter left in text is redacted.
        /// </summary>
        public static string ScrubCredentials(string? content)
        {
            if (string.IsNullOrEmpty(content))
            {
                return string.Empty;
            }
            string trimmed = content.TrimStart();
            if (trimmed.StartsWith('{') && trimmed.Contains("authkey", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
            return AuthKeyParameter.Replace(content, "$1[redacted]");
        }

        /// <summary>
        /// Queue a copy of an inbound text. <paramref name="content"/> is the message text when it is not
        /// ForwardedMessage.Content: for an inbound MMS that field holds the part file names (or the vendor's raw JSON),
        /// so the MMS handler passes the text it extracted from the .txt parts (empty when there were none).
        /// </summary>
        public static Task<bool> EnqueueInboundAsync(MessagingContext db, ForwardedMessage message, AppSettings appSettings, string? content = null)
            => EnqueueAsync(db, appSettings, message.To, new CallTrackingTapMessage
            {
                Id = message.Id,
                From = message.From,
                To = message.To,
                AdditionalRecipients = message.AdditionalRecipients,
                Content = ScrubCredentials(content ?? message.Content),
                MessageType = message.MessageType,
                MessageSource = MessageSource.Incoming,
                DateReceivedUTC = message.DateReceivedUTC,
            });

        // Built from the request, not only the record: the MMS success records carry no Content. The numbers are the
        // normalized ones SendMessageAsync sent (toForward.msisdn and toForward.to: 1NXXNXXXXXX or a short code, the
        // sender removed from a group, unparseable entries dropped), the same form inbound copies use.
        public static Task<bool> EnqueueOutboundAsync(MessagingContext db, MessageRecord record, SendMessageRequest request, string from, string to, AppSettings appSettings)
        {
            string[] recipients = [.. (to ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            return EnqueueAsync(db, appSettings, from ?? string.Empty, new CallTrackingTapMessage
            {
                Id = record.Id,
                From = from ?? string.Empty,
                To = recipients.FirstOrDefault() ?? string.Empty,
                AdditionalRecipients = [.. recipients.Skip(1)],
                Content = ScrubCredentials(request.Message),
                MessageType = record.MessageType,
                MessageSource = MessageSource.Outgoing,
                DateReceivedUTC = record.DateReceivedUTC,
            });
        }

        /// <summary>
        /// Queue a copy of a text if its number is tapped. Runs after the customer's delivery and the message save,
        /// in its own save, and never throws: a problem here is logged and the customer path carries on unchanged.
        /// </summary>
        private static async Task<bool> EnqueueAsync(MessagingContext db, AppSettings appSettings, string trackedNumber, CallTrackingTapMessage message)
        {
            if (!IsConfigured(appSettings))
            {
                return false;
            }

            CallTrackingTapOutboxItem? item = null;
            try
            {
                if (!PhoneNumbersNA.PhoneNumber.TryParse(trackedNumber, out var number) || string.IsNullOrWhiteSpace(number.DialedNumber))
                {
                    return false;
                }

                // Staff's verification text (GET /client/test) is not customer traffic.
                if (IsVerificationTestMessage(number.DialedNumber, message.Content))
                {
                    return false;
                }

                bool tapped = await db.CallTrackingTaps.AsNoTracking().AnyAsync(x => x.AsDialed == number.DialedNumber && x.Enabled);
                if (!tapped)
                {
                    return false;
                }

                // A replay or re-registration forwards the same message id again. The service dedupes too.
                if (await db.CallTrackingTapOutbox.AsNoTracking().AnyAsync(x => x.MessageId == message.Id))
                {
                    return false;
                }

                var now = DateTime.UtcNow;
                item = new CallTrackingTapOutboxItem
                {
                    MessageId = message.Id,
                    AsDialed = number.DialedNumber,
                    Payload = JsonSerializer.Serialize(message, PayloadJson),
                    DateCreatedUTC = now,
                    NextAttemptUTC = now,
                };
                db.CallTrackingTapOutbox.Add(item);
                await db.SaveChangesAsync();
                Enqueued.Inc();
                return true;
            }
            catch (Exception ex)
            {
                // Don't leave a bad row tracked, or the next SaveChanges on this request would fail on it.
                if (item is not null)
                {
                    db.Entry(item).State = EntityState.Detached;
                }
                Log.Error(ex, "[CallTrackingTap] Failed to queue a copy of message {MessageId}. Customer delivery is not affected.", message.Id);
                return false;
            }
        }
    }
}

namespace Messaging
{
    /// <summary>
    /// Posts queued text copies to the call tracking service. Separate from TimedHostedService so a slow IMAP fetch
    /// never holds up copies. One endpoint failure stops the pass and opens a backoff window for that endpoint, so a
    /// down service gets one probe per window instead of a retry per queued copy.
    /// </summary>
    public class CallTrackingTapWorker(ILogger<CallTrackingTapWorker> logger, AppSettings appSettings) : BackgroundService
    {
        private sealed class EndpointState
        {
            public int ConsecutiveFailures;
            public DateTime NextProbeUTC = DateTime.MinValue;
        }

        private readonly Dictionary<string, EndpointState> _endpoints = [];
        private DateTime _lastPruneUTC = DateTime.MinValue;
        private DateTime? _lastServedUTC;

        public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;
        public Func<double> Jitter { get; init; } = Random.Shared.NextDouble;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            CallTrackingTap.Configured.Set(CallTrackingTap.IsConfigured(appSettings) ? 1 : 0);
            if (!CallTrackingTap.IsConfigured(appSettings))
            {
                logger.LogInformation("[CallTrackingTap] CallTrackingTapURL or CallTrackingTapSecret is not set, the tap is off.");
                return;
            }

            // Seeded now, so a worker whose every pass fails still shows up as stale.
            CallTrackingTap.WorkerLastRun.Set((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds);
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(Math.Max(1, appSettings.CallTrackingTap.PollSeconds)));
            try
            {
                do
                {
                    try
                    {
                        using var db = new MessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options);
                        await ProcessOnceAsync(db, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError(ex, "[CallTrackingTap] Delivery pass failed.");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogInformation("[CallTrackingTap] Delivery worker is stopping.");
            }
        }

        public async Task ProcessOnceAsync(MessagingContext db, CancellationToken cancellationToken = default)
        {
            var settings = appSettings.CallTrackingTap;
            string url = appSettings.ConnectionStrings.CallTrackingTapURL;
            string endpoint = CallTrackingTap.EndpointLabel(url);
            var now = Clock();
            _lastServedUTC ??= now;

            if (!_endpoints.TryGetValue(endpoint, out var state))
            {
                state = new EndpointState();
                _endpoints[endpoint] = state;
                // Survive restarts: the last success comes from the outbox, not memory.
                var lastDelivered = await db.CallTrackingTapOutbox.Where(x => x.Status == CallTrackingTapStatus.Delivered)
                    .MaxAsync(x => x.DateDeliveredUTC, cancellationToken);
                if (lastDelivered is not null)
                {
                    CallTrackingTap.LastSuccess.WithLabels(endpoint).Set(ToUnix(lastDelivered.Value));
                }
                CallTrackingTap.ConsecutiveFailures.WithLabels(endpoint).Set(0);
            }

            // Expire copies that are too old to be useful.
            var cutoff = now.AddHours(-settings.MaxAgeHours);
            var expired = await db.CallTrackingTapOutbox
                .Where(x => x.Status == CallTrackingTapStatus.Pending && x.DateCreatedUTC < cutoff)
                .ToListAsync(cancellationToken);
            foreach (var item in expired)
            {
                item.Status = CallTrackingTapStatus.Expired;
                logger.LogWarning("[CallTrackingTap] Expired message {MessageId} after {Attempts} attempts. Last error: {LastError}", item.MessageId, item.Attempts, item.LastError);
            }
            if (expired.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                CallTrackingTap.Expired.Inc(expired.Count);
            }

            // Served: this pass either tried a due copy, had none due, or was inside the endpoint's backoff window
            // (waiting there is the Down alert's business). A backlog draining after an outage is served on every
            // pass, so it never looks stuck however old its copies are.
            if (state.NextProbeUTC > now)
            {
                _lastServedUTC = now;
            }
            else
            {
                var due = await db.CallTrackingTapOutbox
                    .Where(x => x.Status == CallTrackingTapStatus.Pending && x.NextAttemptUTC <= now)
                    .OrderBy(x => x.DateCreatedUTC)
                    .Take(Math.Max(1, settings.BatchSize))
                    .ToListAsync(cancellationToken);
                if (due.Count == 0)
                {
                    _lastServedUTC = now;
                }

                foreach (var item in due)
                {
                    var (outcome, error) = await SendAsync(url, item, settings, cancellationToken);
                    item.Attempts++;
                    _lastServedUTC = now;
                    var at = Clock();

                    if (outcome is Outcome.Delivered)
                    {
                        item.Status = CallTrackingTapStatus.Delivered;
                        item.DateDeliveredUTC = at;
                        item.LastError = string.Empty;
                        state.ConsecutiveFailures = 0;
                        state.NextProbeUTC = DateTime.MinValue;
                        await db.SaveChangesAsync(cancellationToken);
                        CallTrackingTap.Delivered.WithLabels(endpoint).Inc();
                        CallTrackingTap.LastSuccess.WithLabels(endpoint).Set(ToUnix(at));
                    }
                    else if (outcome is Outcome.Rejected)
                    {
                        // The service is up but refuses this copy. Retrying won't help and shouldn't block the queue.
                        item.Status = CallTrackingTapStatus.Failed;
                        item.LastError = error;
                        state.ConsecutiveFailures = 0;
                        state.NextProbeUTC = DateTime.MinValue;
                        await db.SaveChangesAsync(cancellationToken);
                        CallTrackingTap.Failed.WithLabels(endpoint).Inc();
                        logger.LogError("[CallTrackingTap] {Endpoint} rejected message {MessageId}: {Error}", endpoint, item.MessageId, error);
                    }
                    else
                    {
                        // Only the endpoint backs off. Every copy goes to the same endpoint, so a per-copy delay would
                        // only hold old copies back after recovery (out of order, and a false Stuck alert).
                        item.LastError = error;
                        state.ConsecutiveFailures++;
                        state.NextProbeUTC = at + CallTrackingTap.Backoff(state.ConsecutiveFailures, Jitter(), settings);
                        await db.SaveChangesAsync(cancellationToken);
                        CallTrackingTap.AttemptFailures.WithLabels(endpoint).Inc();
                        logger.LogWarning("[CallTrackingTap] {Endpoint} failed ({Failures} in a row), next try after {NextProbe:o}: {Error}", endpoint, state.ConsecutiveFailures, state.NextProbeUTC, error);
                        break;
                    }
                }
            }
            CallTrackingTap.ConsecutiveFailures.WithLabels(endpoint).Set(state.ConsecutiveFailures);

            // Keep the SQLite file small: delivered copies for a week, failed and expired ones for a month. Every
            // PruneMinutes, not every pass, on the (Status, DateCreatedUTC) index.
            if (now - _lastPruneUTC >= TimeSpan.FromMinutes(Math.Max(1, settings.PruneMinutes)))
            {
                _lastPruneUTC = now;
                var deliveredCutoff = now.AddDays(-7);
                var deadCutoff = now.AddDays(-30);
                await db.CallTrackingTapOutbox
                    .Where(x => x.Status == CallTrackingTapStatus.Delivered && x.DateCreatedUTC < deliveredCutoff)
                    .ExecuteDeleteAsync(cancellationToken);
                await db.CallTrackingTapOutbox
                    .Where(x => (x.Status == CallTrackingTapStatus.Failed || x.Status == CallTrackingTapStatus.Expired) && x.DateCreatedUTC < deadCutoff)
                    .ExecuteDeleteAsync(cancellationToken);
            }

            var pending = db.CallTrackingTapOutbox.Where(x => x.Status == CallTrackingTapStatus.Pending);
            int count = await pending.CountAsync(cancellationToken);
            CallTrackingTap.Pending.Set(count);
            if (count > 0)
            {
                var oldest = await pending.MinAsync(x => x.DateCreatedUTC, cancellationToken);
                CallTrackingTap.OldestPendingAge.Set(Math.Max(0, (Clock() - oldest).TotalSeconds));
                CallTrackingTap.Overdue.Set(Math.Max(0, (Clock() - (_lastServedUTC ?? now)).TotalSeconds));
            }
            else
            {
                CallTrackingTap.OldestPendingAge.Set(0);
                CallTrackingTap.Overdue.Set(0);
            }
            CallTrackingTap.WorkerLastRun.Set(ToUnix(Clock()));
        }

        private enum Outcome { Delivered, Rejected, Retry };

        private async Task<(Outcome, string)> SendAsync(string url, CallTrackingTapOutboxItem item, CallTrackingTapSettings settings, CancellationToken cancellationToken)
        {
            if (!CallTrackingTap.IsAllowedEndpointUrl(url))
            {
                return (Outcome.Retry, "insecure_endpoint_url");
            }

            try
            {
                byte[] body = Encoding.UTF8.GetBytes(item.Payload);
                // Signed on every attempt: the service refuses timestamps more than 5 minutes old.
                long timestamp = (long)ToUnix(Clock());
                // UTF-8, the same bytes that were signed.
                using var content = new Flurl.Http.Content.CapturedStringContent(item.Payload, "application/json");

                using var response = await url
                    .WithHeader("X-CT-Timestamp", timestamp.ToString())
                    .WithHeader("X-CT-Signature", CallTrackingTap.Sign(appSettings.ConnectionStrings.CallTrackingTapSecret, "POST", new Uri(url).AbsolutePath, timestamp, body))
                    .WithTimeout(TimeSpan.FromSeconds(Math.Max(1, settings.RequestTimeoutSeconds)))
                    .AllowAnyHttpStatus()
                    .PostAsync(content, cancellationToken: cancellationToken);

                int status = response.StatusCode;
                if (status is >= 200 and < 300)
                {
                    return (Outcome.Delivered, string.Empty);
                }
                // A malformed or oversized copy. Everything else (401, 404, 429, 5xx) may be temporary.
                if (status is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.RequestEntityTooLarge
                    or (int)HttpStatusCode.UnsupportedMediaType or (int)HttpStatusCode.UnprocessableEntity)
                {
                    return (Outcome.Rejected, $"HTTP {status}");
                }
                return (Outcome.Retry, $"HTTP {status}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Connection refused, DNS, TLS or timeout. Keep the message short: no URL, no secret.
                return (Outcome.Retry, ex is FlurlHttpTimeoutException ? "timeout" : ex.GetType().Name);
            }
        }

        private static double ToUnix(DateTime utc)
            => (DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;
    }
}
