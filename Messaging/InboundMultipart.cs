using Flurl.Http;

using Microsoft.EntityFrameworkCore;

using Prometheus;

using Serilog;

using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Models
{
    /// <summary>
    /// Merging of inbound texts that the sender's carrier split into separate SMS marked "(1/2)", "(2/2)" (no UDH, so
    /// FirstPoint can't join them). See InboundMultipart for the rules.
    /// </summary>
    public class InboundMultipartSettings
    {
        // Release a group this many seconds after its newest part when parts are still missing. 0 turns holding off:
        // every text is forwarded at once, as before. Groups that are already held are still released.
        public int HoldSeconds { get; set; } = 15;
        // A group is released at the latest this many seconds after its first part, even if parts keep coming.
        public int MaxHoldSeconds { get; set; } = 60;
        // Forward attempts of a merged text to the client's callback URL before giving up (the message record then
        // stays unsucceeded, so a re-registration replays it like any other failed inbound text).
        public int MaxForwardAttempts { get; set; } = 4;
        public int PollMilliseconds { get; set; } = 1000;
        // Released groups are kept this long for troubleshooting; the Messages table keeps every part regardless.
        public int KeepReleasedDays { get; set; } = 7;
    }

    public enum InboundPartGroupStatus
    {
        // Waiting for more parts.
        Open = 0,
        // Parts are final; the worker forwards it.
        Ready = 1,
        Released = 2,
    }

    /// <summary>One merged text in the making: the parts of one sender's "(n/m)" text to one of our numbers.</summary>
    [Index(nameof(Status), nameof(From), nameof(To), nameof(Total))]
    [Index(nameof(Status), nameof(NextAttemptUtc))]
    public class InboundPartGroup
    {
        [Key]
        public Guid InboundPartGroupId { get; set; } = Guid.NewGuid();
        // As forwarded: 1NXXNXXXXXX or a short code.
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        // m of "(n/m)".
        public int Total { get; set; }
        public InboundPartGroupStatus Status { get; set; } = InboundPartGroupStatus.Open;
        // complete, timeout, superseded or startup.
        public string ReleaseReason { get; set; } = string.Empty;
        public DateTime FirstPartUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastPartUtc { get; set; } = DateTime.UtcNow;
        public DateTime? ReleasedUtc { get; set; }
        // Set at release: the merged text goes out with the lowest part's forward Id, and is recorded on its message record.
        public Guid ForwardId { get; set; }
        public Guid MessageRecordId { get; set; }
        public string MergedContent { get; set; } = string.Empty;
        // The call tracking copy and the email are queued once, before the first forward attempt.
        public bool Queued { get; set; }
        public bool Forwarded { get; set; }
        public int ForwardAttempts { get; set; }
        public DateTime NextAttemptUtc { get; set; } = DateTime.MinValue;
        public string LastError { get; set; } = string.Empty;
    }

    /// <summary>One held part. Its MessageRecord (the raw carrier post) is stored as for any other text.</summary>
    [Index(nameof(InboundPartGroupId))]
    [Index(nameof(From), nameof(To), nameof(ReceivedUtc))]
    public class InboundPartHold
    {
        [Key]
        public Guid InboundPartHoldId { get; set; } = Guid.NewGuid();
        public Guid InboundPartGroupId { get; set; }
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        public int Part { get; set; }
        public int Total { get; set; }
        // The text as received, "(n/m)" included.
        public string Content { get; set; } = string.Empty;
        public Guid MessageRecordId { get; set; }
        public Guid ForwardedMessageId { get; set; }
        // The part's ForwardedMessage without the client secret (ForwardedMessage.ToRedactedJson).
        public string ToForward { get; set; } = string.Empty;
        public DateTime ReceivedUtc { get; set; } = DateTime.UtcNow;
    }

    public enum InboundHoldOutcome
    {
        Held,
        Duplicate,
    }

    public static class InboundMultipartMetrics
    {
        public static readonly Counter PartsHeld = Metrics.CreateCounter("sms_multipart_parts_held_total", "Inbound \"(n/m)\" SMS parts held to be merged.");
        public static readonly Counter GroupsReleased = Metrics.CreateCounter("sms_multipart_groups_released_total",
            "Merged inbound texts released (complete: all parts; timeout: parts missing; superseded: a different text took its place; startup: pending at start).", "reason");
        public static readonly Counter DuplicatesDropped = Metrics.CreateCounter("sms_multipart_duplicate_parts_dropped_total", "Identical repeats of a held part, not forwarded.");
        public static readonly Counter ForwardFailures = Metrics.CreateCounter("sms_multipart_forward_failures_total", "Failed attempts to forward a merged text to the client.", "final");
        public static readonly Gauge GroupsPending = Metrics.CreateGauge("sms_multipart_groups_pending", "Merged texts waiting for parts or to be forwarded.");
    }

    /// <summary>
    /// Some senders' carriers split a long text into separate SMS marked "(1/2)", "(2/2)" with no concatenation header,
    /// so they reach us, and the customer, as separate texts. The gateway holds such parts briefly and forwards them as
    /// one text.
    ///
    /// Held: only a text that starts with "(n/m)" where 2 &lt;= m &lt;= 10 and 1 &lt;= n &lt;= m, to a registered client.
    /// Everything else is forwarded at once as before. Parts are grouped by sender, our number and m.
    ///  - An identical repeat of a part (same sender, number, n/m and text within MaxHoldSeconds) is dropped.
    ///  - A different text for a part number the open group already has (a new part 1 included) releases the open
    ///    group as it is and starts a new one.
    ///  - A group is released at once when all m parts are there; otherwise HoldSeconds after its newest part or
    ///    MaxHoldSeconds after its first, whichever comes first, and at startup.
    ///
    /// Joining (see Merge): parts are sorted by n. A complete group loses its markers; a group with parts missing keeps
    /// every part as received, markers included, so the reader sees the gap. Nothing is ever dropped.
    /// </summary>
    public static partial class InboundMultipart
    {
        public const int MaxParts = 10;

        [GeneratedRegex(@"^\((\d{1,2})/(\d{1,2})\)", RegexOptions.CultureInvariant)]
        private static partial Regex PrefixRegex();

        // Serializes changes to groups between the inbound endpoint and the worker, so a part is never added to a
        // group that is being released. One process serves the gateway, so an in-process lock is enough.
        private static readonly SemaphoreSlim GroupLock = new(1, 1);
        private static readonly SemaphoreSlim WakeSignal = new(0, 1);

        public static bool TryParsePrefix(string? content, out int part, out int total, out int prefixLength)
        {
            part = 0; total = 0; prefixLength = 0;
            if (string.IsNullOrEmpty(content)) { return false; }
            var match = PrefixRegex().Match(content);
            if (!match.Success) { return false; }
            part = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            total = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            prefixLength = match.Length;
            return total >= 2 && total <= MaxParts && part >= 1 && part <= total;
        }

        public static bool IsEnabled(InboundMultipartSettings settings) => settings.HoldSeconds > 0;

        public static bool ShouldHold(InboundMultipartSettings settings, string? content) =>
            IsEnabled(settings) && TryParsePrefix(content, out _, out _, out _);

        /// <summary>
        /// Join the parts of one group.
        ///
        /// Complete group (every part 1..m): each part's "(n/m)" marker is removed, then
        ///  - when one space follows the marker, the part is our own outbound style "(i/n) text" (NonMmsFallback), which
        ///    trims at the break: that space is dropped and the part is joined with one space, or with none when the
        ///    text before it already ends in whitespace;
        ///  - otherwise it is carrier style "(i/n)text", cut at a character position with its own spacing ("... I " +
        ///    "have", or a word split in two): it is appended exactly as received, with no separator.
        /// Incomplete group: the parts are kept as received, markers included, in n order, with one space between two
        /// parts unless there is whitespace at the join already. A single part is returned unchanged.
        /// </summary>
        public static string Merge(IEnumerable<(int Part, string Content)> parts, int total)
        {
            var ordered = parts.OrderBy(p => p.Part).ToList();
            if (ordered.Count == 0) { return string.Empty; }
            if (ordered.Count == 1) { return ordered[0].Content; }

            bool complete = ordered.Count == total && ordered.Select(p => p.Part).SequenceEqual(Enumerable.Range(1, total));
            var text = new StringBuilder();
            foreach (var (_, content) in ordered)
            {
                if (!complete)
                {
                    if (text.Length > 0 && content.Length > 0 && !char.IsWhiteSpace(text[^1]) && !char.IsWhiteSpace(content[0]))
                    {
                        text.Append(' ');
                    }
                    text.Append(content);
                    continue;
                }

                TryParsePrefix(content, out _, out _, out int prefixLength);
                string body = content[prefixLength..];
                if (body.StartsWith(' '))
                {
                    body = body[1..];
                    if (text.Length > 0 && !char.IsWhiteSpace(text[^1]) && (body.Length == 0 || !char.IsWhiteSpace(body[0])))
                    {
                        text.Append(' ');
                    }
                }
                text.Append(body);
            }
            return text.ToString();
        }

        /// <summary>Ask the worker to look at the groups now rather than at its next poll.</summary>
        public static void Wake()
        {
            try
            {
                if (WakeSignal.CurrentCount == 0) { WakeSignal.Release(); }
            }
            catch (SemaphoreFullException)
            {
            }
        }

        public static async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken ct) => await WakeSignal.WaitAsync(timeout, ct);

        /// <summary>
        /// Hold a "(n/m)" part instead of forwarding it. Stores the part's MessageRecord (the raw carrier post) and its
        /// hold row in one save. The record counts as succeeded while held, so a re-registration doesn't replay a lone
        /// part; on release the lowest part's record carries the merged text and the forward result.
        /// Throws on a database error, with nothing saved: the caller then forwards the text on its own.
        /// </summary>
        public static async Task<InboundHoldOutcome> HoldAsync(MessagingContext db, ForwardedMessage part, MessageRecord record,
            InboundMultipartSettings settings, DateTime nowUtc)
        {
            if (!TryParsePrefix(part.Content, out int n, out int m, out _))
            {
                throw new ArgumentException("The text has no (n/m) marker.", nameof(part));
            }

            await GroupLock.WaitAsync();
            try
            {
                var since = nowUtc.AddSeconds(-Math.Max(1, settings.MaxHoldSeconds));
                var repeat = await db.InboundPartHolds.AsNoTracking()
                    .Where(x => x.From == part.From && x.To == part.To && x.Total == m && x.Part == n && x.ReceivedUtc >= since)
                    .ToListAsync();
                var same = repeat.FirstOrDefault(x => x.Content == part.Content);
                if (same is not null)
                {
                    record.RawResponse = $"Identical repeat of part {n}/{m} (message {same.MessageRecordId}, group {same.InboundPartGroupId}); not forwarded.";
                    record.Succeeded = true;
                    db.Messages.Add(record);
                    await db.SaveChangesAsync();
                    InboundMultipartMetrics.DuplicatesDropped.Inc();
                    Log.Information("[Multipart] Dropped an identical repeat of part {Part}/{Total} from {From} to {To} (message {MessageRecordId}).",
                        n, m, part.From, part.To, record.Id);
                    return InboundHoldOutcome.Duplicate;
                }

                var group = await db.InboundPartGroups
                    .Where(x => x.Status == InboundPartGroupStatus.Open && x.From == part.From && x.To == part.To && x.Total == m)
                    .OrderBy(x => x.FirstPartUtc).FirstOrDefaultAsync();
                List<int> parts = group is null ? [] : await db.InboundPartHolds.AsNoTracking()
                    .Where(x => x.InboundPartGroupId == group.InboundPartGroupId).Select(x => x.Part).ToListAsync();

                if (group is not null && parts.Contains(n))
                {
                    // A different text for a part we already have: a new message. Release the open one as it is.
                    group.Status = InboundPartGroupStatus.Ready;
                    group.ReleaseReason = "superseded";
                    Log.Information("[Multipart] Part {Part}/{Total} from {From} to {To} differs from the held one: releasing group {Group} as it is.",
                        n, m, part.From, part.To, group.InboundPartGroupId);
                    group = null;
                    parts = [];
                }

                if (group is null)
                {
                    group = new InboundPartGroup { From = part.From, To = part.To, Total = m, FirstPartUtc = nowUtc, LastPartUtc = nowUtc };
                    db.InboundPartGroups.Add(group);
                }

                group.LastPartUtc = nowUtc;
                parts.Add(n);
                if (parts.Distinct().Count() == m)
                {
                    group.Status = InboundPartGroupStatus.Ready;
                    group.ReleaseReason = "complete";
                }

                db.InboundPartHolds.Add(new InboundPartHold
                {
                    InboundPartGroupId = group.InboundPartGroupId,
                    From = part.From,
                    To = part.To,
                    Part = n,
                    Total = m,
                    Content = part.Content,
                    MessageRecordId = record.Id,
                    ForwardedMessageId = part.Id,
                    ToForward = part.ToRedactedJson(),
                    ReceivedUtc = nowUtc,
                });
                record.RawResponse = $"Held to merge: part {n}/{m} of group {group.InboundPartGroupId}.";
                record.Succeeded = true;
                db.Messages.Add(record);
                await db.SaveChangesAsync();

                InboundMultipartMetrics.PartsHeld.Inc();
                Log.Information("[Multipart] Held part {Part}/{Total} from {From} to {To} in group {Group} (message {MessageRecordId}).",
                    n, m, part.From, part.To, group.InboundPartGroupId, record.Id);
            }
            finally
            {
                GroupLock.Release();
            }
            Wake();
            return InboundHoldOutcome.Held;
        }

        /// <summary>Mark open groups that are due as ready. At startup every group opened before this process started is due.</summary>
        public static async Task<int> MarkDueAsync(MessagingContext db, InboundMultipartSettings settings, DateTime nowUtc, DateTime? startedUtc, CancellationToken ct)
        {
            await GroupLock.WaitAsync(ct);
            try
            {
                var open = await db.InboundPartGroups.Where(x => x.Status == InboundPartGroupStatus.Open).ToListAsync(ct);
                int idle = Math.Max(0, settings.HoldSeconds);
                int cap = Math.Max(1, settings.MaxHoldSeconds);
                int marked = 0;
                foreach (var group in open)
                {
                    string? reason = null;
                    if (startedUtc is not null && group.FirstPartUtc < startedUtc)
                    {
                        reason = "startup";
                    }
                    else if (nowUtc - group.LastPartUtc >= TimeSpan.FromSeconds(idle) || nowUtc - group.FirstPartUtc >= TimeSpan.FromSeconds(cap))
                    {
                        reason = "timeout";
                    }
                    if (reason is null) { continue; }
                    group.Status = InboundPartGroupStatus.Ready;
                    group.ReleaseReason = reason;
                    marked++;
                }
                if (marked > 0)
                {
                    await db.SaveChangesAsync(ct);
                }
                return marked;
            }
            finally
            {
                GroupLock.Release();
            }
        }
    }
}

namespace Messaging
{
    using Models;

    /// <summary>Releases held "(n/m)" parts as one text to every consumer the inbound endpoint feeds. See Models.InboundMultipart.</summary>
    public class InboundMultipartWorker(AppSettings appSettings, Func<MessagingContext> dbFactory,
        Func<string, ForwardedMessage, CancellationToken, Task<string>>? forward = null, TimeProvider? clock = null) : BackgroundService
    {
        private readonly TimeProvider _clock = clock ?? TimeProvider.System;
        private readonly DateTime _startedUtc = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        private DateTime _lastPruneUtc = DateTime.MinValue;
        private InboundMultipartSettings Settings => appSettings.InboundMultipart;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Log.Information("[Multipart] Merging of (n/m) texts is {State} (hold {Hold} s, cap {Cap} s).",
                InboundMultipart.IsEnabled(Settings) ? "on" : "off", Settings.HoldSeconds, Settings.MaxHoldSeconds);
            bool startup = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(startup, stoppingToken);
                    startup = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error(ex, "[Multipart] Worker pass failed.");
                }
                try
                {
                    await InboundMultipart.WaitForWorkAsync(TimeSpan.FromMilliseconds(Math.Max(100, Settings.PollMilliseconds)), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>One pass: mark due groups ready, release ready ones oldest first. Returns the groups released.</summary>
        public async Task<int> RunOnceAsync(bool startup, CancellationToken ct)
        {
            using var db = dbFactory();
            var now = _clock.GetUtcNow().UtcDateTime;
            await InboundMultipart.MarkDueAsync(db, Settings, now, startup ? _startedUtc : null, ct);
            // The endpoint may have completed a group meanwhile: read the groups fresh, not as tracked above.
            db.ChangeTracker.Clear();

            var ready = await db.InboundPartGroups
                .Where(x => x.Status == InboundPartGroupStatus.Ready && x.NextAttemptUtc <= now)
                .OrderBy(x => x.FirstPartUtc).ToListAsync(ct);
            int released = 0;
            foreach (var group in ready)
            {
                try
                {
                    await ReleaseAsync(db, group, now, ct);
                    if (group.Status == InboundPartGroupStatus.Released) { released++; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One bad group must not hold up the others. Try it again later; after MaxForwardAttempts leave its
                    // parts unsucceeded so a re-registration or /message/replay can still deliver them.
                    db.ChangeTracker.Clear();
                    await FailReleaseAsync(db, group.InboundPartGroupId, ex, now, ct);
                }
            }

            InboundMultipartMetrics.GroupsPending.Set(await db.InboundPartGroups.CountAsync(x => x.Status != InboundPartGroupStatus.Released, ct));

            if (now - _lastPruneUtc >= TimeSpan.FromHours(1))
            {
                _lastPruneUtc = now;
                var before = now.AddDays(-Math.Max(1, Settings.KeepReleasedDays));
                var old = db.InboundPartGroups.Where(x => x.Status == InboundPartGroupStatus.Released && x.ReleasedUtc < before).Select(x => x.InboundPartGroupId);
                await db.InboundPartHolds.Where(x => old.Contains(x.InboundPartGroupId)).ExecuteDeleteAsync(ct);
                await db.InboundPartGroups.Where(x => x.Status == InboundPartGroupStatus.Released && x.ReleasedUtc < before).ExecuteDeleteAsync(ct);
            }
            return released;
        }

        private async Task FailReleaseAsync(MessagingContext db, Guid groupId, Exception ex, DateTime now, CancellationToken ct)
        {
            var group = await db.InboundPartGroups.FirstOrDefaultAsync(x => x.InboundPartGroupId == groupId, ct);
            if (group is null) { return; }
            group.ForwardAttempts++;
            group.LastError = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            bool final = group.ForwardAttempts >= Math.Max(1, Settings.MaxForwardAttempts);
            if (final)
            {
                group.Status = InboundPartGroupStatus.Released;
                group.ReleasedUtc = now;
                var ids = await db.InboundPartHolds.Where(x => x.InboundPartGroupId == groupId).Select(x => x.MessageRecordId).ToListAsync(ct);
                foreach (var record in await db.Messages.Where(x => ids.Contains(x.Id)).ToListAsync(ct))
                {
                    record.Succeeded = false;
                    record.RawResponse = $"Could not release merge group {groupId}: {group.LastError}";
                }
            }
            else
            {
                group.NextAttemptUtc = now.AddSeconds(60);
            }
            await db.SaveChangesAsync(ct);
            InboundMultipartMetrics.ForwardFailures.WithLabels(final ? "true" : "false").Inc();
            Log.Error(ex, "[Multipart] Could not release group {Group} (attempt {Attempt}, final {Final}).", groupId, group.ForwardAttempts, final);
        }

        private async Task ReleaseAsync(MessagingContext db, InboundPartGroup group, DateTime now, CancellationToken ct)
        {
            var parts = await db.InboundPartHolds.AsNoTracking()
                .Where(x => x.InboundPartGroupId == group.InboundPartGroupId).OrderBy(x => x.Part).ToListAsync(ct);
            if (parts.Count == 0)
            {
                group.Status = InboundPartGroupStatus.Released;
                group.ReleasedUtc = now;
                await db.SaveChangesAsync(ct);
                return;
            }

            var lowest = parts[0];
            var message = JsonSerializer.Deserialize<ForwardedMessage>(lowest.ToForward) ?? new ForwardedMessage();
            if (!group.Queued)
            {
                group.ForwardId = lowest.ForwardedMessageId;
                group.MessageRecordId = lowest.MessageRecordId;
                group.MergedContent = InboundMultipart.Merge(parts.Select(x => (x.Part, x.Content)), group.Total);
            }
            message.Id = group.ForwardId;
            message.Content = group.MergedContent;
            // When the first part reached us, so the merged text sorts where the conversation began.
            message.DateReceivedUTC = parts.Select(x => JsonSerializer.Deserialize<ForwardedMessage>(x.ToForward)?.DateReceivedUTC ?? x.ReceivedUtc).Min();
            message.ClientSecret = string.Empty;

            bool toParsed = PhoneNumbersNA.PhoneNumber.TryParse(message.To, out var toNumber);
            var client = !toParsed || string.IsNullOrWhiteSpace(toNumber.DialedNumber) ? null
                : await db.ClientRegistrations.AsNoTracking().FirstOrDefaultAsync(x => x.AsDialed == toNumber.DialedNumber, ct);

            var ids = parts.Select(x => x.MessageRecordId).ToList();
            var records = await db.Messages.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
            var representative = records.FirstOrDefault(x => x.Id == group.MessageRecordId);

            if (!group.Queued)
            {
                // Same order as the inbound endpoint: the call tracking copy, then the email. Both are safe to repeat
                // after a crash: the tap dedupes on the message id, the email on the message record.
                await CallTrackingTap.EnqueueInboundAsync(db, message, appSettings);
                if (client is not null && client.EmailVerified && !string.IsNullOrWhiteSpace(client.Email)
                    && !await db.EmailDigestItems.AnyAsync(x => x.MessageRecordId == group.MessageRecordId, ct))
                {
                    await EmailDigestOutbox.EnqueueAsync(db, client, message, group.MessageRecordId, null);
                }

                foreach (var record in records.Where(x => x.Id != group.MessageRecordId))
                {
                    record.RawResponse = $"Merged into message {group.MessageRecordId} (forward Id {group.ForwardId}, group {group.InboundPartGroupId}).";
                    record.Succeeded = true;
                }
                if (representative is not null)
                {
                    representative.ToForward = message.ToRedactedJson();
                    representative.RawResponse = $"Merged {parts.Count} of {group.Total} parts ({group.ReleaseReason}), group {group.InboundPartGroupId}.";
                }
                group.Queued = true;
                await db.SaveChangesAsync(ct);
                InboundMultipartMetrics.GroupsReleased.WithLabels(group.ReleaseReason).Inc();
                Log.Information("[Multipart] Released group {Group} from {From} to {To}: {Parts} of {Total} parts ({Reason}), forward Id {ForwardId}.",
                    group.InboundPartGroupId, group.From, group.To, parts.Count, group.Total, group.ReleaseReason, group.ForwardId);
            }

            if (client is null)
            {
                Log.Information("[Multipart] {To} is not onboarded for texting (no client registration); merged text {ForwardId} stored, not forwarded.", message.To, group.ForwardId);
                if (representative is not null)
                {
                    // Not a failure: unsucceeded so a later registration replays the merged text.
                    NotOnboarded.Mark(representative);
                }
                group.Status = InboundPartGroupStatus.Released;
                group.ReleasedUtc = now;
                await db.SaveChangesAsync(ct);
                return;
            }

            message.ClientSecret = client.ClientSecret;
            try
            {
                string response = forward is not null
                    ? await forward(client.CallbackUrl, message, ct)
                    : await (await client.CallbackUrl.WithTimeout(TimeSpan.FromSeconds(30)).PostJsonAsync(message, cancellationToken: ct)).GetStringAsync();
                group.Forwarded = true;
                group.Status = InboundPartGroupStatus.Released;
                group.ReleasedUtc = now;
                group.LastError = string.Empty;
                if (representative is not null)
                {
                    representative.RawResponse = response;
                    representative.Succeeded = true;
                }
                Log.Information("[Multipart] Forwarded merged text {ForwardId} from {From} to {To}.", group.ForwardId, message.From, message.To);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                string error = ex.Message;
                if (ex is FlurlHttpException flurl)
                {
                    error = ForwardFailure.Describe(flurl, await flurl.GetResponseStringAsync());
                }
                group.ForwardAttempts++;
                group.LastError = error.Length > 500 ? error[..500] : error;
                bool final = group.ForwardAttempts >= Math.Max(1, Settings.MaxForwardAttempts);
                if (final)
                {
                    group.Status = InboundPartGroupStatus.Released;
                    group.ReleasedUtc = now;
                }
                else
                {
                    group.NextAttemptUtc = now.AddSeconds(30 * Math.Pow(2, group.ForwardAttempts - 1));
                }
                if (representative is not null)
                {
                    // Unsucceeded with the merged text in ToForward: a re-registration or /message/replay sends the merged text.
                    representative.RawResponse = $"Failed to forward message to {message.To} at {client.CallbackUrl} {group.LastError}";
                    representative.Succeeded = false;
                }
                InboundMultipartMetrics.ForwardFailures.WithLabels(final ? "true" : "false").Inc();
                Log.Error("[Multipart] Failed to forward merged text {ForwardId} to {To} (attempt {Attempt}, final {Final}): {Error}",
                    group.ForwardId, message.To, group.ForwardAttempts, final, group.LastError);
            }
            await db.SaveChangesAsync(ct);
        }
    }
}
