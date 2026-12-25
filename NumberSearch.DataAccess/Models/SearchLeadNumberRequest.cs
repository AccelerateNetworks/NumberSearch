using Dapper;

using Npgsql;

using Serilog;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess.Models
{
    public enum NumberRequestResult
    {
        Requested,
        AlreadyRequested,
        NotAvailable,
        TooMany,
        Failed
    }

    /// <summary>
    /// A number a lead asked us for because the checkout can't sell it. Nothing is ordered or reserved with a carrier:
    /// staff work it from the Leads page in Ops.
    /// </summary>
    public class SearchLeadNumberRequest
    {
        public Guid SearchLeadNumberRequestId { get; set; }
        public Guid SearchLeadId { get; set; }
        public string DialedNumber { get; set; } = string.Empty;
        public string IngestedFrom { get; set; } = string.Empty;
        public bool Spare { get; set; }
        public DateTime DateRequested { get; set; }
        public DateTime? DateClosed { get; set; }
        public string ClosedBy { get; set; } = string.Empty;

        public const int MaximumOpenPerLead = 25;

        /// <summary>
        /// Save a request for a number the lead can see right now. What the lead may see is checked again inside the insert.
        /// </summary>
        public static async Task<NumberRequestResult> CreateAsync(Guid searchLeadId, string dialedNumber, NumberVisibility visibility, DateTime now, string connectionString)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                var values = new { searchLeadId, dialedNumber, now };

                var open = (await connection.QueryAsync<string>("SELECT \"DialedNumber\" FROM public.\"SearchLeadNumberRequests\" WHERE \"SearchLeadId\" = @searchLeadId AND \"DateClosed\" IS NULL", values)
                    .ConfigureAwait(false)).AsList();

                if (open.Contains(dialedNumber))
                {
                    return NumberRequestResult.AlreadyRequested;
                }

                if (open.Count >= MaximumOpenPerLead)
                {
                    return NumberRequestResult.TooMany;
                }

                const string insert = "INSERT INTO public.\"SearchLeadNumberRequests\" (\"SearchLeadId\", \"DialedNumber\", \"IngestedFrom\", \"Spare\", \"DateRequested\") ";

                // A carrier we order from by hand. BulkVS and FirstPointCom go through the cart instead.
                var saved = await connection.ExecuteAsync(insert +
                    "SELECT @searchLeadId, p.\"DialedNumber\", p.\"IngestedFrom\", false, @now FROM public.\"PhoneNumbers\" p " +
                    $"WHERE p.\"DialedNumber\" = @dialedNumber AND NOT p.\"Purchased\" AND {NumberInventory.NotBulkVS} AND p.\"IngestedFrom\" NOT IN ('FirstPointCom', 'OwnedNumber') " +
                    "ON CONFLICT DO NOTHING", values).ConfigureAwait(false);

                if (saved == 0 && visibility.Spares)
                {
                    // One of ours. The unique index lets only one lead hold it at a time.
                    saved = await connection.ExecuteAsync(insert +
                        $"SELECT @searchLeadId, o.\"DialedNumber\", o.\"IngestedFrom\", true, @now FROM public.\"OwnedPhoneNumbers\" o " +
                        $"WHERE o.\"DialedNumber\" = @dialedNumber AND {NumberInventory.SpareFilter} " +
                        "AND EXISTS (SELECT 1 FROM public.\"SearchLeads\" l WHERE l.\"SearchLeadId\" = @searchLeadId AND l.\"Trusted\") LIMIT 1 " +
                        "ON CONFLICT DO NOTHING", values).ConfigureAwait(false);
                }

                return saved > 0 ? NumberRequestResult.Requested : NumberRequestResult.NotAvailable;
            }
            catch (Exception ex)
            {
                Log.Error("[Leads] Failed to save a request for {DialedNumber} by lead {SearchLeadId}. {Message}", dialedNumber, searchLeadId, ex.Message);
                return NumberRequestResult.Failed;
            }
        }

        /// <summary>
        /// The numbers this lead has asked for and that we haven't dealt with. Empty when anything goes wrong.
        /// </summary>
        public static async Task<HashSet<string>> GetOpenNumbersAsync(Guid searchLeadId, string connectionString)
        {
            if (searchLeadId == Guid.Empty)
            {
                return [];
            }

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);

                return [.. await connection
                    .QueryAsync<string>("SELECT \"DialedNumber\" FROM public.\"SearchLeadNumberRequests\" WHERE \"SearchLeadId\" = @searchLeadId AND \"DateClosed\" IS NULL", new { searchLeadId })
                    .ConfigureAwait(false)];
            }
            catch (Exception ex)
            {
                Log.Error("[Leads] Failed to read the number requests of lead {SearchLeadId}. {Message}", searchLeadId, ex.Message);
                return [];
            }
        }
    }
}
