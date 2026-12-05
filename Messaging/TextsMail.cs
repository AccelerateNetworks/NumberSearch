using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

using Microsoft.EntityFrameworkCore;

using MimeKit;

using Prometheus;

using Serilog;

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Models
{
    /// <summary>
    /// Settings for forwarding texts to email (section "TextsMail" in appsettings). Secrets stay in ConnectionStrings:
    /// EmailUsername/EmailPassword (SmtpHost and ImapHost login), TextsMailNewUsername/TextsMailNewPassword (NewSmtpHost
    /// login during the warm-up), TextsMailUnsubscribeSecret and TextsMailSuppressionToken (shared with the mail server).
    /// The defaults reproduce the old behavior on mxroute; the swap to the new server is a config change.
    /// </summary>
    public class TextsMailSettings
    {
        public string Domain { get; set; } = "texts.acceleratenetworks.com";
        public string SmtpHost { get; set; } = "witcher.mxrouting.net";
        public int SmtpPort { get; set; } = 587;
        public string ImapHost { get; set; } = "witcher.mxrouting.net";
        // 0 lets MailKit pick (143 with STARTTLS).
        public int ImapPort { get; set; } = 0;
        // Warm-up: this share (0 to 100) of recipients, chosen by a stable hash of the address, is sent through NewSmtpHost.
        public string NewSmtpHost { get; set; } = string.Empty;
        public int NewSmtpPort { get; set; } = 587;
        public int NewServerPercent { get; set; } = 0;
        // Return-path domain for VERP bounces (bounces+user=domain@ReturnPathDomain). Used only on a server that owns it:
        // NewSmtpHost, or SmtpHost once UseReturnPathOnPrimary is set at cutover.
        public string ReturnPathDomain { get; set; } = string.Empty;
        public bool UseReturnPathOnPrimary { get; set; } = false;
        // e.g. https://mail.texts.acceleratenetworks.com/u/ ; empty = no List-Unsubscribe header.
        public string UnsubscribeBaseUrl { get; set; } = string.Empty;
        // e.g. https://mail.texts.acceleratenetworks.com/v1/ ; empty = no suppression lookups.
        public string SuppressionApiUrl { get; set; } = string.Empty;
        public int SuppressionCacheSeconds { get; set; } = 300;
        // Digest: texts in one conversation (client email, dialed number, texter) are batched into one email.
        public int DigestWindowSeconds { get; set; } = 120;
        public int DigestMaxMessages { get; set; } = 10;
        // Send the first text of a quiet conversation at once and batch only the follow-ups.
        public bool DigestSendFirstImmediately { get; set; } = true;
        public int DigestPollSeconds { get; set; } = 5;
        // 0: keep retrying transient failures (backoff up to 15 min) until MaxAgeHours; otherwise give up after this many.
        public int MaxSendAttempts { get; set; } = 0;
        public int MaxAgeHours { get; set; } = 24;
        // Only turn an emailed reply into a text when it comes from the address registered for that number.
        public bool RequireRegisteredSender { get; set; } = false;
        public string FeedbackIdSender { get; set; } = "acceleratenetworks";
    }

    /// <summary>
    /// Unsubscribe tokens, byte-identical to textsmail/tokens.py on the mail server:
    /// v1.base64url(lower(email) + "|" + scope).base64url(HMAC-SHA256(secret, "v1." + payload)), no padding.
    /// </summary>
    public static class UnsubscribeToken
    {
        public static string Make(string secret, string email, string scope)
        {
            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new ArgumentException("unsubscribe secret is empty", nameof(secret));
            }
            email = email.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(email) || email.Contains('|') || scope.Contains('|'))
            {
                throw new ArgumentException("bad email or scope");
            }
            string payload = B64(Encoding.UTF8.GetBytes($"{email}|{scope}"));
            string signed = $"v1.{payload}";
            string sig = B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(signed)));
            return $"{signed}.{sig}";
        }

        public static (string Email, string Scope)? Verify(string secret, string token)
        {
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(token)) { return null; }
            var parts = token.Trim().Split('.');
            if (parts.Length != 3 || parts[0] != "v1") { return null; }
            string expected = B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"v1.{parts[1]}")));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[2]))) { return null; }
            try
            {
                string s = parts[1].Replace('-', '+').Replace('_', '/');
                s += new string('=', (4 - s.Length % 4) % 4);
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(s)).Split('|', 2);
                return decoded.Length == 2 ? (decoded[0], decoded[1]) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Message-IDs that carry the conversation, so an emailed reply routes back to the right numbers from its
    /// In-Reply-To/References headers even if the subject was edited. Every email in a conversation also references a
    /// fixed thread root so mail clients keep the conversation in one thread.
    /// </summary>
    public static partial class MailThreading
    {
        public static string ThreadRootId(string texter, string dialed, string domain) => $"sms.{texter}.{dialed}@{domain}";

        public static string NewMessageId(string texter, string dialed, string domain) => $"sms.{texter}.{dialed}.{Guid.NewGuid():N}@{domain}";

        [GeneratedRegex(@"sms\.(\d{3,15})\.(\d{3,15})[.@]")]
        private static partial Regex ConversationRegex();

        /// <summary>(texter, dialed) from any Message-ID in the given header values, newest reference last.</summary>
        public static (string Texter, string Dialed)? FromReferences(IEnumerable<string?> ids)
        {
            (string, string)? found = null;
            foreach (var id in ids)
            {
                if (string.IsNullOrEmpty(id)) { continue; }
                foreach (Match m in ConversationRegex().Matches(id))
                {
                    found = (m.Groups[1].Value, m.Groups[2].Value);
                }
            }
            return found;
        }
    }

    public readonly record struct DigestEntry(Guid MessageRecordId, DateTime ReceivedUtc, string Content, string[] AttachmentPaths);

    public static class EmailComposer
    {
        public const string SubjectFormat = "New text message from {0} to {1}";

        /// <summary>
        /// One email for one or more texts in a conversation. The subject stays the same for every email in the
        /// conversation (the inbound parser and Gmail's threading both rely on it).
        /// </summary>
        public static MimeMessage BuildForward(TextsMailSettings settings, string unsubscribeSecret, string senderLogin, string clientEmail,
            string texter, string dialed, string asDialed, string webTextingUrl, IReadOnlyList<DigestEntry> entries)
        {
            var message = new MimeMessage
            {
                Subject = string.Format(SubjectFormat, texter, dialed),
                MessageId = MailThreading.NewMessageId(texter, dialed, settings.Domain),
                Date = DateTimeOffset.UtcNow,
            };
            message.From.Add(new MailboxAddress($"Text from {texter}", $"{texter}@{settings.Domain}"));
            if (!string.IsNullOrWhiteSpace(senderLogin) && MailboxAddress.TryParse(senderLogin, out var senderAddress))
            {
                message.Sender = new MailboxAddress("Accelerate Networks", senderAddress.Address);
            }
            message.To.Add(MailboxAddress.Parse(clientEmail));
            string root = MailThreading.ThreadRootId(texter, dialed, settings.Domain);
            message.InReplyTo = root;
            message.References.Add(root);

            // Machine generated: keeps vacation responders from answering (their replies would become texts).
            message.Headers.Add("Auto-Submitted", "auto-generated");
            message.Headers.Add("X-Auto-Response-Suppress", "OOF, AutoReply");
            message.Headers.Add("Feedback-ID", $"{dialed}:sms-forward:texts:{settings.FeedbackIdSender}");

            string? unsubscribeUrl = UnsubscribeUrl(settings, unsubscribeSecret, clientEmail, dialed);
            if (unsubscribeUrl is not null)
            {
                message.Headers.Add("List-Unsubscribe", $"<{unsubscribeUrl}>");
                message.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
            }

            var ordered = entries.OrderBy(x => x.ReceivedUtc).ToArray();
            var html = new StringBuilder();
            var text = new StringBuilder();
            foreach (var entry in ordered)
            {
                var local = DateTime.SpecifyKind(entry.ReceivedUtc, DateTimeKind.Utc).ToLocalTime();
                string encoded = WebUtility.HtmlEncode(entry.Content).Replace("\n", "<br/>");
                html.Append($"<p>{encoded}</p>");
                if (ordered.Length > 1)
                {
                    html.Append($"<p style='color:#666;font-size:small'>{local:g}</p>");
                }
                text.AppendLine(entry.Content);
                if (ordered.Length > 1) { text.AppendLine($"  ({local:g})"); }
                text.AppendLine();
            }
            var first = DateTime.SpecifyKind(ordered[0].ReceivedUtc, DateTimeKind.Utc).ToLocalTime();
            string context = ordered.Length == 1
                ? $"You've received a new text message from {texter} to {asDialed} at {first}."
                : $"You've received {ordered.Length} text messages from {texter} to {asDialed} starting at {first}.";
            string webTexting = string.IsNullOrWhiteSpace(webTextingUrl) ? string.Empty
                : $"<p>Reply to this email to text {texter} back, or reply in <a href='{WebUtility.HtmlEncode(webTextingUrl)}' target='_blank'>Web Texting</a> from <a href='https://acceleratenetworks.com/Phones/WebTexting' target='_blank'>Accelerate Networks</a> 🚀</p>";
            string unsubscribe = unsubscribeUrl is null ? string.Empty
                : $"<p style='font-size:small'><a href='{WebUtility.HtmlEncode(unsubscribeUrl)}'>Stop emailing texts to {WebUtility.HtmlEncode(asDialed)}</a></p>";

            var builder = new BodyBuilder
            {
                HtmlBody = $"<!DOCTYPE html><html><head><title></title></head><body>{html}<div class='moz-signature'><hr/>{webTexting}<p>{WebUtility.HtmlEncode(context)}</p>{unsubscribe}</div></body></html>",
                TextBody = $"{text}--\nReply to this email to text {texter} back.\n{context}\n" + (unsubscribeUrl is null ? string.Empty : $"Stop emailing these texts: {unsubscribeUrl}\n"),
            };
            foreach (var path in ordered.SelectMany(x => x.AttachmentPaths).Where(p => IsSafeAttachmentPath(p) && File.Exists(p)))
            {
                builder.Attachments.Add(path);
            }
            message.Body = builder.ToMessageBody();
            return message;
        }

        public static string? UnsubscribeUrl(TextsMailSettings settings, string secret, string clientEmail, string scope)
        {
            if (string.IsNullOrWhiteSpace(settings.UnsubscribeBaseUrl) || string.IsNullOrWhiteSpace(secret)) { return null; }
            return settings.UnsubscribeBaseUrl.TrimEnd('/') + "/" + UnsubscribeToken.Make(secret, clientEmail, scope);
        }

        public static bool IsSafeAttachmentPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) { return false; }
            var segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            return !segments.Any(s => s == "..");
        }

        /// <summary>VERP return path bounces+user=domain@ReturnPathDomain, or plain bounces@ when the local part would be too long.</summary>
        public static string VerpReturnPath(string returnPathDomain, string recipient)
        {
            if (string.IsNullOrWhiteSpace(recipient)) { return $"bounces@{returnPathDomain}"; }
            var at = recipient.LastIndexOf('@');
            if (at <= 0 || at >= recipient.Length - 1) { return $"bounces@{returnPathDomain}"; }
            string local = $"bounces+{recipient[..at]}={recipient[(at + 1)..]}".ToLowerInvariant();
            return local.Length <= 64 && !local.Contains('"') && !local.Contains(' ') ? $"{local}@{returnPathDomain}" : $"bounces@{returnPathDomain}";
        }
    }

    public enum SmtpRoute { Primary, New }

    public static class MailTransport
    {
        /// <summary>Stable per-recipient choice so one address does not bounce between servers during the warm-up.</summary>
        public static SmtpRoute ChooseRoute(TextsMailSettings settings, string recipient)
        {
            if (string.IsNullOrWhiteSpace(settings.NewSmtpHost) || settings.NewServerPercent <= 0) { return SmtpRoute.Primary; }
            if (settings.NewServerPercent >= 100) { return SmtpRoute.New; }
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(recipient.Trim().ToLowerInvariant()));
            return BitConverter.ToUInt16(hash, 0) % 100 < settings.NewServerPercent ? SmtpRoute.New : SmtpRoute.Primary;
        }

        public static async Task SendAsync(MimeMessage message, TextsMailSettings settings, AppSettings.Connectionstrings secrets, CancellationToken ct)
        {
            var recipient = message.To.Mailboxes.First().Address;
            var route = ChooseRoute(settings, recipient);
            (string host, int port, string user, string pass) = route == SmtpRoute.New
                ? (settings.NewSmtpHost, settings.NewSmtpPort, secrets.TextsMailNewUsername, secrets.TextsMailNewPassword)
                : (settings.SmtpHost, settings.SmtpPort, secrets.EmailUsername, secrets.EmailPassword);
            bool ownsReturnPath = !string.IsNullOrWhiteSpace(settings.ReturnPathDomain) && (route == SmtpRoute.New || settings.UseReturnPathOnPrimary);
            var envelopeFrom = ownsReturnPath
                ? new MailboxAddress(string.Empty, EmailComposer.VerpReturnPath(settings.ReturnPathDomain, recipient))
                : new MailboxAddress(string.Empty, user);
            if (route == SmtpRoute.New && message.Sender is not null && !string.IsNullOrWhiteSpace(user))
            {
                message.Sender = new MailboxAddress(message.Sender.Name, user);
            }

            using var smtp = new MailKit.Net.Smtp.SmtpClient();
            await smtp.ConnectAsync(host, port, SecureSocketOptions.StartTls, ct).ConfigureAwait(false);
            await smtp.AuthenticateAsync(user, pass, ct).ConfigureAwait(false);
            await smtp.SendAsync(message, envelopeFrom, message.To.Mailboxes, ct).ConfigureAwait(false);
            await smtp.DisconnectAsync(true, ct).ConfigureAwait(false);
            TextsMailMetrics.Sent.WithLabels(route.ToString().ToLowerInvariant()).Inc();
        }
    }

    public readonly record struct SuppressionResult(bool Suppressed, string? Reason, bool LookupFailed);

    public interface ISuppressionChecker
    {
        Task<SuppressionResult> CheckAsync(string email, string scope, CancellationToken ct);
    }

    /// <summary>
    /// Asks the mail server's suppression list (GET {SuppressionApiUrl}suppression?email=&amp;scope=) and caches answers.
    /// Fails open: if the lookup is down the email is sent and a warning logged; the mail server still rejects globally
    /// suppressed recipients at submission, so only per-number unsubscribes can slip through while it is down.
    /// </summary>
    public sealed class HttpSuppressionChecker(TextsMailSettings settings, string token, HttpClient? http = null) : ISuppressionChecker
    {
        private const int MaxCacheEntries = 10_000;
        private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private readonly Dictionary<string, (SuppressionResult Result, DateTime Until)> _cache = [];
        private readonly Lock _lock = new();

        public static bool IsAllowedApiUrl(string? url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

        public async Task<SuppressionResult> CheckAsync(string email, string scope, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(settings.SuppressionApiUrl)) { return new(false, null, false); }
            if (!IsAllowedApiUrl(settings.SuppressionApiUrl))
            {
                TextsMailMetrics.SuppressionLookupFailures.Inc();
                Log.Warning("[TextsMail] SuppressionApiUrl must use HTTPS (or loopback HTTP); skipping lookup.");
                return new(false, null, true);
            }
            string key = $"{email.Trim().ToLowerInvariant()}|{scope}";
            var now = DateTime.UtcNow;
            lock (_lock)
            {
                if (_cache.TryGetValue(key, out var hit) && hit.Until > now) { return hit.Result; }
            }
            try
            {
                var url = $"{settings.SuppressionApiUrl.TrimEnd('/')}/suppression?email={Uri.EscapeDataString(email)}&scope={Uri.EscapeDataString(scope)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var result = new SuppressionResult(doc.RootElement.GetProperty("suppressed").GetBoolean(),
                    doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null, false);
                lock (_lock)
                {
                    if (_cache.Count >= MaxCacheEntries)
                    {
                        foreach (var expired in _cache.Where(e => e.Value.Until <= now).Select(e => e.Key).ToList())
                        {
                            _cache.Remove(expired);
                        }
                        if (_cache.Count >= MaxCacheEntries)
                        {
                            _cache.Clear();
                        }
                    }
                    _cache[key] = (result, DateTime.UtcNow.AddSeconds(settings.SuppressionCacheSeconds));
                }
                return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                TextsMailMetrics.SuppressionLookupFailures.Inc();
                string detail = ex is HttpRequestException hre && hre.StatusCode is not null
                    ? $"{ex.GetType().Name} HTTP {(int)hre.StatusCode}"
                    : ex.GetType().Name;
                Log.Warning("[TextsMail] Suppression lookup failed ({Error}); sending anyway.", detail);
                return new(false, null, true);
            }
        }
    }

    public enum EmailDigestStatus { Pending, Sent, Suppressed, Failed, Expired };

    /// <summary>A text waiting to be emailed. Rows of one conversation are sent together as one email.</summary>
    [Index(nameof(Status), nameof(NextAttemptUtc))]
    public class EmailDigestItem
    {
        [Key]
        public Guid EmailDigestItemId { get; set; } = Guid.NewGuid();
        public Guid MessageRecordId { get; set; }
        public string ClientEmail { get; set; } = string.Empty;
        // Customer's number as on the text (11 digits) and as registered (10 digits).
        public string Dialed { get; set; } = string.Empty;
        public string AsDialed { get; set; } = string.Empty;
        // The other party (the texter).
        public string Texter { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        // Comma separated local paths of MMS parts to attach.
        public string AttachmentPaths { get; set; } = string.Empty;
        public string WebTextingUrl { get; set; } = string.Empty;
        public DateTime ReceivedUtc { get; set; } = DateTime.UtcNow;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public EmailDigestStatus Status { get; set; } = EmailDigestStatus.Pending;
        public DateTime? SentUtc { get; set; }
        public DateTime NextAttemptUtc { get; set; } = DateTime.MinValue;
        public int Attempts { get; set; }
        public string LastError { get; set; } = string.Empty;
        public string EmailMessageId { get; set; } = string.Empty;

        public string ConversationKey => $"{ClientEmail.ToLowerInvariant()}|{Dialed}|{Texter}";
    }

    public static class DigestPlanner
    {
        /// <summary>
        /// Which pending items to send now, grouped per conversation (at most DigestMaxMessages per email).
        /// A conversation is due when it has DigestMaxMessages waiting, or, with DigestSendFirstImmediately, when nothing
        /// was emailed for it in the last window (so the first text goes out at once and follow-ups wait for the window);
        /// without it, when its oldest waiting text is a window old.
        /// </summary>
        public static List<List<EmailDigestItem>> SelectDue(IEnumerable<EmailDigestItem> pending, IReadOnlyDictionary<string, DateTime> lastSentUtc,
            DateTime nowUtc, TextsMailSettings settings)
        {
            var window = TimeSpan.FromSeconds(Math.Max(0, settings.DigestWindowSeconds));
            int max = Math.Max(1, settings.DigestMaxMessages);
            var due = new List<List<EmailDigestItem>>();
            foreach (var group in pending.Where(x => x.Status == EmailDigestStatus.Pending && x.NextAttemptUtc <= nowUtc)
                .GroupBy(x => x.ConversationKey))
            {
                var items = group.OrderBy(x => x.ReceivedUtc).ThenBy(x => x.CreatedUtc).ToList();
                bool ready;
                if (items.Count >= max)
                {
                    ready = true;
                }
                else if (settings.DigestSendFirstImmediately)
                {
                    ready = !lastSentUtc.TryGetValue(group.Key, out var last) || nowUtc - last >= window;
                }
                else
                {
                    ready = nowUtc - items[0].CreatedUtc >= window;
                }
                if (!ready) { continue; }
                for (int i = 0; i < items.Count; i += max)
                {
                    due.Add(items.Skip(i).Take(max).ToList());
                }
            }
            return due;
        }
    }

    public static class TextsMailMetrics
    {
        public static readonly Counter Sent = Metrics.CreateCounter("texts_email_sent_total", "Emails of forwarded texts accepted by the SMTP server.", "route");
        public static readonly Counter TextsEmailed = Metrics.CreateCounter("texts_email_texts_total", "Texts included in sent emails (more than emails when digests batch).");
        public static readonly Counter Suppressed = Metrics.CreateCounter("texts_email_suppressed_total", "Texts not emailed because the address is on the suppression list.");
        public static readonly Counter Failures = Metrics.CreateCounter("texts_email_send_failures_total", "Failed email send attempts.", "permanent");
        public static readonly Counter SuppressionLookupFailures = Metrics.CreateCounter("texts_email_suppression_lookup_failures_total", "Suppression list lookups that failed (sent anyway).");
        public static readonly Gauge Pending = Metrics.CreateGauge("texts_email_outbox_pending", "Texts waiting to be emailed.");
        public static readonly Counter InboundRejected = Metrics.CreateCounter("texts_email_inbound_rejected_total", "Inbound emails not turned into texts.", "reason");
    }

    public static partial class EmailDigestOutbox
    {
        [GeneratedRegex(@"</p>\s*<p>", RegexOptions.IgnoreCase)]
        private static partial Regex ParagraphBreak();

        /// <summary>MMS text parts are stored as "&lt;p&gt;part&lt;/p&gt;..."; the email encodes content, so turn that back into lines.</summary>
        public static string PlainFromParagraphs(string html) =>
            WebUtility.HtmlDecode(Regex.Replace(ParagraphBreak().Replace(html ?? string.Empty, "\n"), "</?p>", string.Empty, RegexOptions.IgnoreCase)).Trim();

        /// <summary>Queue a text for emailing. Never throws: a failure here must not fail the inbound text.</summary>
        public static async Task EnqueueAsync(MessagingContext db, ClientRegistration client, ForwardedMessage text, Guid messageRecordId, IEnumerable<string>? attachmentPaths, string? content = null)
        {
            try
            {
                string webTexting = string.Empty;
                if (Uri.TryCreate(client.CallbackUrl, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    webTexting = uri.GetLeftPart(UriPartial.Authority);
                }
                var paths = (attachmentPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
                db.EmailDigestItems.Add(new EmailDigestItem
                {
                    MessageRecordId = messageRecordId,
                    ClientEmail = client.Email.Trim(),
                    Dialed = text.To,
                    AsDialed = client.AsDialed,
                    Texter = text.From,
                    Content = content ?? text.Content ?? string.Empty,
                    AttachmentPaths = paths.Length == 0 ? string.Empty : JsonSerializer.Serialize(paths),
                    WebTextingUrl = webTexting,
                    ReceivedUtc = text.DateReceivedUTC,
                });
                await db.SaveChangesAsync();
                TextsMailMetrics.Pending.Inc();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[TextsMail] Failed to queue text {MessageRecordId} for email.", messageRecordId);
            }
        }
    }

    /// <summary>Sends queued texts as emails, batching per conversation (see DigestPlanner).</summary>
    public class EmailDigestWorker(AppSettings appSettings, ISuppressionChecker suppression, Func<MessagingContext> dbFactory,
        Func<MimeMessage, CancellationToken, Task>? send = null, TimeProvider? clock = null) : BackgroundService
    {
        private readonly TimeProvider _clock = clock ?? TimeProvider.System;
        private TextsMailSettings Settings => appSettings.TextsMail;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, Settings.DigestPollSeconds)));
            try
            {
                do
                {
                    try
                    {
                        await RunOnceAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error(ex, "[TextsMail] Digest worker pass failed.");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async Task<int> RunOnceAsync(CancellationToken ct)
        {
            using var db = dbFactory();
            var now = _clock.GetUtcNow().UtcDateTime;
            var window = TimeSpan.FromSeconds(Settings.DigestWindowSeconds);

            var expireBefore = now.AddHours(-Settings.MaxAgeHours);
            await db.EmailDigestItems.Where(x => x.Status == EmailDigestStatus.Pending && x.CreatedUtc < expireBefore)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, EmailDigestStatus.Expired), ct);

            var pending = await db.EmailDigestItems.Where(x => x.Status == EmailDigestStatus.Pending).ToListAsync(ct);
            TextsMailMetrics.Pending.Set(pending.Count);
            if (pending.Count == 0) { return 0; }

            var since = now - window;
            var recent = await db.EmailDigestItems.Where(x => x.Status == EmailDigestStatus.Sent && x.SentUtc >= since)
                .Select(x => new { x.ClientEmail, x.Dialed, x.Texter, x.SentUtc }).ToListAsync(ct);
            var lastSent = recent.GroupBy(x => $"{x.ClientEmail.ToLowerInvariant()}|{x.Dialed}|{x.Texter}")
                .ToDictionary(g => g.Key, g => g.Max(x => x.SentUtc!.Value));

            int emails = 0;
            foreach (var group in DigestPlanner.SelectDue(pending, lastSent, now, Settings))
            {
                await SendGroupAsync(db, group, now, ct);
                await db.SaveChangesAsync(ct);
                emails++;
            }
            return emails;
        }

        private async Task SendGroupAsync(MessagingContext db, List<EmailDigestItem> group, DateTime now, CancellationToken ct)
        {
            var first = group[0];
            var check = await suppression.CheckAsync(first.ClientEmail, first.Dialed, ct);
            if (check.Suppressed)
            {
                foreach (var item in group)
                {
                    item.Status = EmailDigestStatus.Suppressed;
                    item.LastError = $"suppressed: {check.Reason}";
                }
                TextsMailMetrics.Suppressed.Inc(group.Count);
                Log.Information("[TextsMail] Not emailing {Count} texts to {Dialed}: address suppressed ({Reason}).", group.Count, first.Dialed, check.Reason);
                return;
            }

            MimeMessage message;
            try
            {
                message = EmailComposer.BuildForward(Settings, appSettings.ConnectionStrings.TextsMailUnsubscribeSecret, appSettings.ConnectionStrings.EmailUsername,
                    first.ClientEmail, first.Texter, first.Dialed, first.AsDialed, first.WebTextingUrl,
                    [.. group.Select(x => new DigestEntry(x.MessageRecordId, x.ReceivedUtc, x.Content,
                        ParseAttachmentPaths(x.AttachmentPaths)))]);
            }
            catch (Exception ex) when (ex is ParseException or ArgumentException or FormatException)
            {
                MarkFailed(group, $"cannot build email: {ex.Message}", permanent: true, now);
                return;
            }

            try
            {
                if (send is not null)
                {
                    await send(message, ct);
                }
                else
                {
                    await MailTransport.SendAsync(message, Settings, appSettings.ConnectionStrings, ct);
                }
            }
            catch (MailKit.Net.Smtp.SmtpCommandException ex) when (ex.ErrorCode == MailKit.Net.Smtp.SmtpErrorCode.RecipientNotAccepted && (int)ex.StatusCode >= 500)
            {
                // The mail server refuses this recipient (on its suppression list, or the address is bad).
                MarkFailed(group, $"recipient refused: {(int)ex.StatusCode} {ex.Message}", permanent: true, now);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MarkFailed(group, ex.Message, permanent: false, now);
                return;
            }

            var ids = group.Select(x => x.MessageRecordId).ToList();
            var summary = JsonSerializer.Serialize(new { MessageId = message.MessageId, message.Subject, To = first.ClientEmail, Texts = group.Count, SentUtc = now });
            foreach (var item in group)
            {
                item.Status = EmailDigestStatus.Sent;
                item.SentUtc = now;
                item.EmailMessageId = message.MessageId ?? string.Empty;
            }
            foreach (var record in await db.Messages.Where(x => ids.Contains(x.Id)).ToListAsync(ct))
            {
                record.ForwardedToEmail = true;
                record.EmailMessage = summary;
            }
            TextsMailMetrics.TextsEmailed.Inc(group.Count);
            Log.Information("[TextsMail] Emailed {Count} texts from {Texter} to {Dialed} as {MessageId}.", group.Count, first.Texter, first.Dialed, message.MessageId);
        }

        public static string[] ParseAttachmentPaths(string? stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) { return []; }
            if (stored.TrimStart().StartsWith('['))
            {
                try { return JsonSerializer.Deserialize<string[]>(stored) ?? []; }
                catch (JsonException) { }
            }
            return stored.Split(',', StringSplitOptions.RemoveEmptyEntries);
        }

        private void MarkFailed(List<EmailDigestItem> group, string error, bool permanent, DateTime now)
        {
            foreach (var item in group)
            {
                item.Attempts++;
                item.LastError = error.Length > 500 ? error[..500] : error;
                if (permanent || (Settings.MaxSendAttempts > 0 && item.Attempts >= Settings.MaxSendAttempts))
                {
                    item.Status = EmailDigestStatus.Failed;
                }
                else
                {
                    item.NextAttemptUtc = now.AddSeconds(Math.Min(900, 30 * Math.Pow(2, item.Attempts - 1)));
                }
            }
            TextsMailMetrics.Failures.WithLabels(permanent ? "true" : "false").Inc();
            Log.Warning("[TextsMail] Email of {Count} texts to {Dialed} failed (permanent: {Permanent}): {Error}", group.Count, group[0].Dialed, permanent, error);
        }
    }

    public readonly record struct InboundEmail(string Subject, string Content, string To, string From, string SenderAddress);

    public static partial class InboundEmailParser
    {
        [GeneratedRegex(@"from\s+(\d{3,15})\s+to\s+(\d{3,15})", RegexOptions.IgnoreCase)]
        private static partial Regex SubjectRegex();

        [GeneratedRegex(@"^\s*(On .+wrote:|-{2,}\s*Original Message\s*-{2,}|From:\s.+|_{5,}|Sent from my .+|Get Outlook for .+)\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex QuoteStartRegex();

        /// <summary>
        /// Work out which conversation an emailed reply belongs to: In-Reply-To/References first (our Message-IDs carry the
        /// numbers), then the subject ("... from TEXTER to DIALED"). To is the customer's number, From the texter's, matching
        /// what TimedHostedService expects. Returns null when the email cannot be routed.
        /// </summary>
        public static InboundEmail? Parse(MimeMessage message, string domain = "texts.acceleratenetworks.com")
        {
            string? body = message.TextBody;
            if (body is null && message.HtmlBody is not null)
            {
                body = Regex.Replace(Regex.Replace(message.HtmlBody, @"<(br|/p|/div)[^>]*>", "\n", RegexOptions.IgnoreCase), "<[^>]+>", string.Empty);
                body = WebUtility.HtmlDecode(body);
            }
            if (string.IsNullOrWhiteSpace(body)) { return null; }

            var ids = new List<string?> { message.InReplyTo };
            ids.AddRange(message.References);
            var conversation = MailThreading.FromReferences(ids);
            if (conversation is null)
            {
                var m = SubjectRegex().Match(message.Subject ?? string.Empty);
                if (!m.Success) { return null; }
                conversation = (m.Groups[1].Value, m.Groups[2].Value);
            }
            string content = ReplyText(body, domain);
            if (string.IsNullOrWhiteSpace(content)) { return null; }
            string sender = message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty;
            return new InboundEmail(message.Subject ?? string.Empty, content, conversation.Value.Dialed, conversation.Value.Texter, sender);
        }

        /// <summary>The new text of a reply: everything before the quoted original, signature or client footer.</summary>
        public static string ReplyText(string body, string domain = "texts.acceleratenetworks.com")
        {
            var lines = new List<string>();
            var all = body.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < all.Length; i++)
            {
                var line = all[i].TrimEnd();
                if (line == "--" || line == "-- " || line.StartsWith('>') || QuoteStartRegex().IsMatch(line)) { break; }
                // Any line naming our own address belongs to the quoted original (e.g. "... <1206...@texts...> wrote:").
                if (line.Contains($"@{domain}", StringComparison.OrdinalIgnoreCase)) { break; }
                // Clients hard-wrap a long "On <date> <name> wrote:" over two or three lines.
                if (line.TrimStart().StartsWith("On ", StringComparison.Ordinal)
                    && all.Skip(i).Take(3).Any(l => l.TrimEnd().EndsWith("wrote:", StringComparison.Ordinal))) { break; }
                lines.Add(line);
            }
            var text = string.Join("\n", lines).Trim();
            return text.Length > 1600 ? text[..1600] : text;
        }

        public static async Task<ReadOnlyMemory<InboundEmail>> FetchAsync(TextsMailSettings settings, string username, string password, CancellationToken cls)
        {
            using var client = new ImapClient();
            await client.ConnectAsync(settings.ImapHost, settings.ImapPort, SecureSocketOptions.StartTls, cls);
            await client.AuthenticateAsync(username, password, cls);
            var inbox = client.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadWrite, cls);
            // NotSeen rather than Recent: \Recent belongs to whichever IMAP session sees a message first, so a second
            // session (an admin, a mail client, a retry after a crash) made the API skip mail forever. The date bound stops
            // a mailbox with old unread mail from being replayed as texts.
            var query = SearchQuery.NotSeen.And(SearchQuery.DeliveredAfter(DateTime.UtcNow.AddDays(-2)));
            var uids = await inbox.SearchAsync(query, cls);
            List<InboundEmail> emails = [];
            foreach (var uid in uids)
            {
                try
                {
                    var message = await inbox.GetMessageAsync(uid, cls);
                    var parsed = Parse(message, settings.Domain);
                    if (parsed is null)
                    {
                        TextsMailMetrics.InboundRejected.WithLabels("unparseable").Inc();
                        Log.Warning("[Email] Skipped inbound email {MessageId}: no conversation or no reply text.", message.MessageId);
                    }
                    else if (message.Headers.Contains("Auto-Submitted") && !string.Equals(message.Headers["Auto-Submitted"], "no", StringComparison.OrdinalIgnoreCase))
                    {
                        TextsMailMetrics.InboundRejected.WithLabels("auto_submitted").Inc();
                        Log.Information("[Email] Skipped automatic reply {MessageId} ({AutoSubmitted}).", message.MessageId, message.Headers["Auto-Submitted"]);
                    }
                    else
                    {
                        emails.Add(parsed.Value);
                    }
                }
                finally
                {
                    _ = await inbox.StoreAsync(uid, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen) { Silent = true }, cls);
                }
            }
            await client.DisconnectAsync(true, cls);
            return emails.ToArray().AsMemory();
        }
    }
}
