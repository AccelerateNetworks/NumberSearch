using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using Models;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Messaging
{
    /// <summary>
    /// The network that receives a text, from an LRN dip. Web Texting uses it to make pictures and videos small enough
    /// for that network. The SPID is the host network, so a number of a reseller answers with the network it runs on.
    /// </summary>
    public static class CarrierLookup
    {
        /// <summary>Most numbers in one request. Every number that isn't cached costs a paid dip.</summary>
        public const int MaxNumbers = 20;

        /// <summary>"att", "verizon", "tmobile", "bandwidth" (hosts Google Voice), "other", or null when the dip failed.</summary>
        public static string? Name(LrnInfo? info)
        {
            if (info is null)
            {
                return null;
            }

            return info.Spid?.Trim().ToUpperInvariant() switch
            {
                "6214" => "att",
                "6006" => "verizon",
                "6529" or "392A" => "tmobile",
                _ => NonMmsFallback.IsBandwidth(info) ? "bandwidth" : "other",
            };
        }

        /// <summary>
        /// The carrier of each number, by the number as it was sent. Null when it isn't known: the caller must then use
        /// its own safe default. Numbers aren't written to the log.
        /// </summary>
        public static async Task<Results<Ok<Dictionary<string, string?>>, BadRequest<string>>> CarriersAsync(
            CarrierRequest request, AppSettings appSettings, CancellationToken cancellationToken) =>
            await LookupAsync(request, NonMmsFallback.BulkVSDip(appSettings.ConnectionStrings.BulkVSAPIKEY), cancellationToken);

        public static async Task<Results<Ok<Dictionary<string, string?>>, BadRequest<string>>> LookupAsync(
            CarrierRequest request, Func<string, CancellationToken, Task<LrnInfo?>>? dip, CancellationToken cancellationToken = default)
        {
            string[] numbers = [.. (request?.Numbers ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()];
            if (numbers.Length is 0 or > MaxNumbers)
            {
                return TypedResults.BadRequest($"Send 1 to {MaxNumbers} numbers.");
            }

            var answers = await Task.WhenAll(numbers.Select(async number =>
            {
                // Short codes and numbers outside of the NANP have no LRN.
                bool valid = PhoneNumbersNA.PhoneNumber.TryParse(number, out var parsed)
                    && parsed.Type is not PhoneNumbersNA.NumberType.ShortCode;
                return (number, carrier: valid
                    ? Name(await NonMmsFallback.DipWithCacheAsync(parsed.DialedNumber ?? string.Empty, dip, cancellationToken))
                    : null);
            }));

            return TypedResults.Ok(answers.ToDictionary(x => x.number, x => x.carrier));
        }
    }

    public class CarrierRequest
    {
        public string[] Numbers { get; set; } = [];
    }
}
