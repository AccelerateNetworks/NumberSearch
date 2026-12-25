using NumberSearch.DataAccess.BulkVS;

using Prometheus;

using Serilog;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Messaging
{
    /// <summary>
    /// How the API handles a long text that FirstPoint rejects as MMS because the recipient can't receive MMS.
    /// </summary>
    public enum NonMmsFallbackMode
    {
        /// <summary>Return FirstPoint's error, as before this feature existed.</summary>
        Off,
        /// <summary>Decide and log what would happen, count it in the metrics, but still return FirstPoint's error.</summary>
        DryRun,
        /// <summary>Send the text as SMS instead.</summary>
        On,
    }

    /// <summary>
    /// What to do with a text-only MMS that FirstPoint rejected.
    /// </summary>
    public enum NonMmsFallbackOutcome
    {
        /// <summary>The rejection wasn't "Destination not MMS enabled", so nothing changes.</summary>
        NotApplicable,
        Disabled,
        GroupMessage,
        HasMedia,
        DipUnavailable,
        NotBandwidth,
        DryRun,
        SendAsSms,
    }

    /// <summary>
    /// The parts of an LRN dip this feature uses.
    /// </summary>
    public sealed record LrnInfo(string Spid, string Ocn, string Lec, string Lrn);

    /// <summary>
    /// FirstPoint rejects an MMS with subcode -57 ("No route: Destination not MMS enabled") when the recipient can't
    /// take MMS. Almost all of those recipients are numbers on Bandwidth.com CLEC (SPID 979E), which hosts Google Voice:
    /// 47 of the 53 distinct recipients that got -57 through 2026-12-05 dip to 979E. They take SMS fine, so a text over
    /// 160 characters (which this API sends as an MMS) reaches them as SMS instead.
    ///
    /// The fallback only applies when every one of these holds: FirstPoint answered -57, there is one recipient, the
    /// message has no media, and an LRN dip says the recipient is on Bandwidth. Anything else keeps the old behaviour.
    /// </summary>
    public static class NonMmsFallback
    {
        public const int FirstPointNotMmsEnabledSubcode = -57;
        public const string BandwidthSpid = "979E";

        /// <summary>Most characters in one SMS part when the whole text is GSM-7 (counted in septets).</summary>
        public const int Gsm7PartLimit = 160;
        /// <summary>Most UTF-16 code units in one SMS part when the text needs UCS-2, so every part is one segment.</summary>
        public const int Ucs2PartLimit = 70;

        /// <summary>How long a caller waits for a dip unless it says otherwise.</summary>
        static readonly TimeSpan DipTimeout = TimeSpan.FromSeconds(5);
        /// <summary>When a dip itself counts as failed.</summary>
        static readonly TimeSpan DipLimit = TimeSpan.FromSeconds(20);
        static readonly TimeSpan DipCacheTtl = TimeSpan.FromDays(1);
        static readonly TimeSpan DipFailureCacheTtl = TimeSpan.FromMinutes(5);
        const int DipCacheMaxEntries = 10_000;

        static readonly Counter Decisions = Metrics.CreateCounter(
            "messaging_non_mms_fallback_total",
            "Text-only MMS that FirstPoint rejected as 'Destination not MMS enabled' (-57), by what the API did about it.",
            new CounterConfiguration { LabelNames = ["outcome"] });

        static readonly Counter Parts = Metrics.CreateCounter(
            "messaging_non_mms_fallback_sms_parts_total",
            "SMS parts sent to FirstPoint by the non-MMS fallback, by result.",
            new CounterConfiguration { LabelNames = ["result"] });

        static readonly Counter Dips = Metrics.CreateCounter(
            "messaging_lrn_dip_total",
            "LRN dips and answers from their cache, by result.",
            new CounterConfiguration { LabelNames = ["result"] });

        static readonly ConcurrentDictionary<string, (LrnInfo? Info, DateTimeOffset Expires)> DipCache = new();
        static readonly ConcurrentDictionary<string, Lazy<Task<LrnInfo?>>> DipsInFlight = new();

        /// <summary>Clock for the dip cache, replaceable in tests.</summary>
        public static TimeProvider Clock { get; set; } = TimeProvider.System;

        public static NonMmsFallbackMode ParseMode(string? value) =>
            Enum.TryParse<NonMmsFallbackMode>(value?.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode)
                ? mode
                : NonMmsFallbackMode.Off;

        public static bool IsBandwidth(LrnInfo? info) =>
            info is not null
            && (string.Equals(info.Spid?.Trim(), BandwidthSpid, StringComparison.OrdinalIgnoreCase)
                || (info.Lec ?? string.Empty).StartsWith("BANDWIDTH.COM", StringComparison.OrdinalIgnoreCase));

        public static void Count(NonMmsFallbackOutcome outcome)
        {
            if (outcome is not NonMmsFallbackOutcome.NotApplicable)
            {
                Decisions.WithLabels(outcome.ToString()).Inc();
            }
        }

        public static void CountPart(bool sent) => Parts.WithLabels(sent ? "sent" : "failed").Inc();

        /// <summary>
        /// Decide what to do with a text-only MMS that FirstPoint rejected. <paramref name="recipients"/> is the comma
        /// separated list sent to FirstPoint, ex. "12065551234".
        /// </summary>
        public static async Task<(NonMmsFallbackOutcome Outcome, LrnInfo? Lrn)> DecideAsync(
            int firstPointSubcode,
            string recipients,
            bool hasMedia,
            NonMmsFallbackMode mode,
            Func<string, CancellationToken, Task<LrnInfo?>>? dip,
            CancellationToken cancellationToken = default)
        {
            if (firstPointSubcode != FirstPointNotMmsEnabledSubcode)
            {
                return (NonMmsFallbackOutcome.NotApplicable, null);
            }

            if (mode is NonMmsFallbackMode.Off)
            {
                return (NonMmsFallbackOutcome.Disabled, null);
            }

            if (string.IsNullOrWhiteSpace(recipients) || recipients.Contains(','))
            {
                // A group message can't be split into one-to-one SMS without losing the group.
                return (NonMmsFallbackOutcome.GroupMessage, null);
            }

            if (hasMedia)
            {
                return (NonMmsFallbackOutcome.HasMedia, null);
            }

            var lrn = await DipWithCacheAsync(recipients.Trim(), dip, cancellationToken, useCachedFailure: false);
            if (lrn is null)
            {
                return (NonMmsFallbackOutcome.DipUnavailable, null);
            }

            if (!IsBandwidth(lrn))
            {
                return (NonMmsFallbackOutcome.NotBandwidth, lrn);
            }

            return (mode is NonMmsFallbackMode.DryRun ? NonMmsFallbackOutcome.DryRun : NonMmsFallbackOutcome.SendAsSms, lrn);
        }

        /// <summary>
        /// LRN dip with an in-memory cache: answers are kept for a day, failures for 5 minutes so a vendor outage isn't
        /// retried on every message. Returns null when the dip isn't configured, fails, or takes longer than
        /// <paramref name="wait"/> (5 seconds unless given).
        ///
        /// A dip costs money once it is sent, so it is never thrown away: everybody who asks for the same number shares
        /// one dip, and it finishes and fills the cache even when nobody waits for it anymore.
        /// </summary>
        /// <param name="useCachedFailure">False asks again although the last dip failed less than 5 minutes ago.</param>
        /// <param name="mayDip">Called before a dip is sent. False answers null without a dip.</param>
        public static async Task<LrnInfo?> DipWithCacheAsync(
            string number,
            Func<string, CancellationToken, Task<LrnInfo?>>? dip,
            CancellationToken cancellationToken = default,
            TimeSpan? wait = null,
            bool useCachedFailure = true,
            Func<bool>? mayDip = null)
        {
            if (dip is null)
            {
                Dips.WithLabels("not_configured").Inc();
                return null;
            }

            string key = NormalizeTen(number);
            if (DipCache.TryGetValue(key, out var cached) && cached.Expires > Clock.GetUtcNow() && (cached.Info is not null || useCachedFailure))
            {
                Dips.WithLabels(cached.Info is null ? "cached_failure" : "cache_hit").Inc();
                return cached.Info;
            }

            if (!DipsInFlight.TryGetValue(key, out var running))
            {
                if (mayDip is not null && !mayDip())
                {
                    Dips.WithLabels("over_budget").Inc();
                    return null;
                }
                running = DipsInFlight.GetOrAdd(key, k => new Lazy<Task<LrnInfo?>>(() => DipAndStoreAsync(k, dip)));
            }

            try
            {
                return await running.Value.WaitAsync(wait ?? DipTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                Dips.WithLabels("not_waited").Inc();
                return null;
            }
        }

        /// <summary>One dip, not tied to the request that started it. Never throws.</summary>
        static async Task<LrnInfo?> DipAndStoreAsync(string key, Func<string, CancellationToken, Task<LrnInfo?>> dip)
        {
            LrnInfo? info = null;
            try
            {
                info = await dip(key, CancellationToken.None).WaitAsync(DipLimit);
                if (info is not null && string.IsNullOrWhiteSpace(info.Spid) && string.IsNullOrWhiteSpace(info.Lec))
                {
                    info = null;
                }
            }
            catch (Exception ex)
            {
                // Only the type: a dip URL carries the API key, and some exception messages include the URL.
                Log.Warning("LRN dip failed with {ExceptionType}", ex.GetType().Name);
                info = null;
            }

            Dips.WithLabels(info is null ? "error" : "ok").Inc();

            var now = Clock.GetUtcNow();
            if (DipCache.Count >= DipCacheMaxEntries)
            {
                foreach (var entry in DipCache.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
                {
                    DipCache.TryRemove(entry, out _);
                }
                if (DipCache.Count >= DipCacheMaxEntries)
                {
                    DipCache.Clear();
                }
            }

            // First the cache, then the end of the shared dip, so that there is no moment without either.
            DipCache[key] = (info, now + (info is null ? DipFailureCacheTtl : DipCacheTtl));
            DipsInFlight.TryRemove(key, out _);
            return info;
        }

        public static void ClearCache()
        {
            DipCache.Clear();
            DipsInFlight.Clear();
        }

        /// <summary>The 10 digit NANP number, ex. "12065551234" becomes "2065551234".</summary>
        public static string NormalizeTen(string number)
        {
            string digits = new([.. number.Where(char.IsAsciiDigit)]);
            return digits.Length == 11 && digits[0] == '1' ? digits[1..] : digits;
        }

        /// <summary>
        /// The production dip: BulkVS's LRN service (the same one NumberSearch.Mvc, Ops and Ingest use), keyed by
        /// ConnectionStrings:BulkVSAPIKEY. Null when the key isn't set, which turns the fallback off.
        /// </summary>
        public static Func<string, CancellationToken, Task<LrnInfo?>>? BulkVSDip(string? apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return null;
            }

            return async (number, _) =>
            {
                var result = await LrnBulkCnam.GetAsync(number.AsMemory(), apiKey.AsMemory());
                return string.IsNullOrWhiteSpace(result.spid) && string.IsNullOrWhiteSpace(result.lec)
                    ? null
                    : new LrnInfo(result.spid ?? string.Empty, result.ocn ?? string.Empty, result.lec ?? string.Empty, result.lrn ?? string.Empty);
            };
        }

        // GSM 03.38 default alphabet and the characters reached through its escape (each of those costs two septets).
        const string Gsm7Basic =
            "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ\u001BÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?" +
            "¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";
        const string Gsm7Extended = "^{}\\[~]|€\f";
        static readonly HashSet<char> Gsm7BasicSet = [.. Gsm7Basic];
        static readonly HashSet<char> Gsm7ExtendedSet = [.. Gsm7Extended];

        /// <summary>True when every character of the text can be sent in the GSM-7 alphabet.</summary>
        public static bool IsGsm7(string text) => text.All(c => Gsm7BasicSet.Contains(c) || Gsm7ExtendedSet.Contains(c));

        /// <summary>Septets for GSM-7 text, UTF-16 code units otherwise: the unit the part limits are counted in.</summary>
        public static int SmsLength(string text, bool gsm7) => gsm7 ? text.Sum(c => Gsm7ExtendedSet.Contains(c) ? 2 : 1) : text.Length;

        /// <summary>
        /// Split a text into numbered SMS, ex. "(1/3) ...", each small enough to be a single SMS segment on its own: 160
        /// septets when the whole text is GSM-7, 70 UTF-16 code units when it needs UCS-2 (emoji, curly quotes, most
        /// accents). It breaks at whitespace where it can and never inside a surrogate pair. A text that already fits
        /// in one segment is returned as is, without a number.
        ///
        /// FirstPoint's SMS API takes plain text with no field for a concatenation header (UDH), so the API can't link
        /// the parts itself; they arrive as separate texts, in order.
        /// </summary>
        public static string[] SplitIntoSmsParts(string text)
        {
            text = text.Trim();
            bool gsm7 = IsGsm7(text);
            int limit = gsm7 ? Gsm7PartLimit : Ucs2PartLimit;

            if (SmsLength(text, gsm7) <= limit)
            {
                return [text];
            }

            // The "(i/n) " prefix grows with the digits in n, so retry with room for a longer prefix until the count fits.
            for (int digits = 1; digits < 6; digits++)
            {
                int room = limit - (4 + 2 * digits);
                var chunks = new List<string>();
                int start = 0;

                while (start < text.Length)
                {
                    // Take as many characters as fit in the room.
                    int cut = start;
                    int used = 0;
                    while (cut < text.Length)
                    {
                        int width = char.IsHighSurrogate(text[cut]) && cut + 1 < text.Length ? 2 : 1;
                        int cost = gsm7 ? SmsLength(text.Substring(cut, width), true) : width;
                        if (used + cost > room)
                        {
                            break;
                        }
                        used += cost;
                        cut += width;
                    }

                    if (cut < text.Length)
                    {
                        // Prefer to break at the last whitespace inside the chunk.
                        int space = cut;
                        while (space > start && !char.IsWhiteSpace(text[space]))
                        {
                            space--;
                        }
                        if (space > start)
                        {
                            cut = space;
                        }
                    }

                    if (cut == start)
                    {
                        // A single character wider than the room can't happen with these limits, but never loop forever.
                        cut = Math.Min(text.Length, start + 1);
                    }

                    chunks.Add(text[start..cut].TrimEnd());
                    start = cut;
                    while (start < text.Length && char.IsWhiteSpace(text[start]))
                    {
                        start++;
                    }
                }

                if (chunks.Count.ToString(CultureInfo.InvariantCulture).Length <= digits)
                {
                    return [.. chunks.Select((chunk, i) => $"({i + 1}/{chunks.Count}) {chunk}")];
                }
            }

            throw new InvalidOperationException("The text is too long to split into SMS parts.");
        }
    }
}
