using Flurl.Http;

using Microsoft.EntityFrameworkCore;

using Prometheus;

namespace Models
{
    /// <summary>
    /// An inbound text to one of our numbers that has no client registration: the number is not onboarded for texting.
    /// That is not a failed forward. The text is stored with this RawResponse and Succeeded = false, so a later
    /// /client/register still replays it (see ReplayCandidatesAsync), while failure lists and the lost-texts alert
    /// leave it out by the prefix. The carrier gets 200, as for a forwarded text.
    /// </summary>
    public static class NotOnboarded
    {
        public const string Prefix = "Not onboarded:";
        public const string RawResponse = Prefix + " no texting registration for this number.";
        public const string CarrierAnswer = "The incoming message was received. This number is not onboarded for texting, so it was stored and not forwarded.";

        public static readonly Counter Texts = Metrics.CreateCounter("sms_inbound_not_onboarded_total",
            "Inbound texts to a number with no texting registration: stored for a later registration, not forwarded.", "type");

        static NotOnboarded()
        {
            // Publish both series at 0, so a rate() works before the first text.
            Texts.WithLabels("sms");
            Texts.WithLabels("mms");
        }

        /// <summary>Mark an inbound record as not onboarded and count it.</summary>
        public static void Mark(MessageRecord record)
        {
            record.RawResponse = RawResponse;
            record.Succeeded = false;
            Texts.WithLabels(record.MessageType is MessageType.MMS ? "mms" : "sms").Inc();
        }

        public static bool Is(MessageRecord record) => record.RawResponse.StartsWith(Prefix, StringComparison.Ordinal);
    }

    public static class InboundReplay
    {
        public const int MaxTexts = 30;
        public const int MaxAgeDays = 14;

        /// <summary>
        /// The inbound texts to resend when a number is registered: unsucceeded SMS and MMS to it from the last 14 days,
        /// failed forwards and not-onboarded texts alike. The newest 30, oldest first so the client gets them in order.
        /// </summary>
        public static async Task<List<MessageRecord>> CandidatesAsync(MessagingContext db, string dialedNumber, DateTime nowUtc)
        {
            var since = nowUtc.AddDays(-MaxAgeDays);
            var newest = await db.Messages
                .Where(x => x.To.Contains(dialedNumber) && x.MessageSource == MessageSource.Incoming
                    && (x.MessageType == MessageType.SMS || x.MessageType == MessageType.MMS)
                    && !x.Succeeded && x.DateReceivedUTC > since)
                .OrderByDescending(x => x.DateReceivedUTC)
                .Take(MaxTexts)
                .ToListAsync();
            newest.Reverse();
            return newest;
        }
    }

    public static class ForwardFailure
    {
        /// <summary>
        /// What went wrong with a forward to a client's callback: the HTTP status and body when the client answered,
        /// otherwise the error itself (DNS, connect, TLS, timeout), which used to be stored as nothing.
        /// </summary>
        public static string Describe(FlurlHttpException ex, string responseBody)
        {
            if (ex.StatusCode is int status)
            {
                return $"{status} {responseBody}".TrimEnd();
            }
            if (ex is FlurlHttpTimeoutException)
            {
                return "timed out";
            }
            return ex.InnerException?.Message ?? ex.Message;
        }
    }
}
