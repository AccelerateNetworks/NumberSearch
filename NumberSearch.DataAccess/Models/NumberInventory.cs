using Dapper;

using Npgsql;

using Serilog;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess.Models
{
    /// <summary>
    /// Which numbers a visitor may see. Everyone sees every carrier except BulkVS.
    /// </summary>
    /// <param name="BulkVS"> Numbers we can order from BulkVS. </param>
    /// <param name="Spares"> Our own unassigned numbers. They are not for general sale. </param>
    public readonly record struct NumberVisibility(bool BulkVS, bool Spares)
    {
        public static NumberVisibility Everyone => new(false, false);
        public static NumberVisibility StaffLink => new(true, false);
        public static NumberVisibility TrustedLead => new(true, true);

        /// <summary>
        /// May this visitor see and buy a number that came from this source?
        /// </summary>
        public bool CanSee(string? ingestedFrom) => (ingestedFrom ?? string.Empty).Trim() switch
        {
            NumberInventory.SpareSource => Spares,
            var source => BulkVS || !source.Equals("BulkVS", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// The numbers behind the Search page, filtered by what the visitor may see. Use this instead of the search
    /// methods on PhoneNumber for anything a visitor can reach.
    /// </summary>
    public static class NumberInventory
    {
        public const int PageSize = 50;

        /// <summary>
        /// The IngestedFrom of our own unassigned numbers in search results. It is never stored in PhoneNumbers.
        /// </summary>
        public const string SpareSource = "Spare";

        /// <summary>
        /// Only these two are ever ordered from a supplier by the background worker after checkout.
        /// </summary>
        public static bool IsOrderedAutomatically(string? ingestedFrom) => ingestedFrom is "BulkVS" or "FirstPointCom";

        /// <summary>
        /// The checkout can complete these. "OwnedNumber" is a number of ours that was put up for sale on purpose:
        /// the worker assigns it to the order and buys nothing. All others can only be requested.
        /// </summary>
        public static bool CanCheckOut(string? ingestedFrom) => IsOrderedAutomatically(ingestedFrom) || ingestedFrom is "OwnedNumber";

        /// <summary>
        /// Our own numbers that nobody uses: marked Unassigned, tied to no customer, PBX or emergency record, and never part
        /// of an order or a port. Written for the alias "o".
        /// </summary>
        internal const string SpareFilter = """
            o."Status" = 'Unassigned' AND o."Active"
            AND o."DialedNumber" ~ '^[2-9][0-9]{9}$'
            AND coalesce(btrim(o."BillingClientId"), '') = ''
            AND coalesce(btrim(o."OwnedBy"), '') = ''
            AND coalesce(btrim(o."Notes"), '') IN ('', 'Unassigned')
            AND coalesce(btrim(o."FusionPBXClientId"), '') = ''
            AND o."FPBXDomainId" IS NULL AND o."FPBXDestinationId" IS NULL
            AND o."EmergencyInformationId" IS NULL
            AND NOT EXISTS (SELECT 1 FROM public."EmergencyInformation" x WHERE x."DialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."ProductOrders" x WHERE x."DialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."ProductOrders" x WHERE x."PortedDialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."PurchasedPhoneNumbers" x WHERE x."DialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."PortedPhoneNumbers" x WHERE x."PortedDialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."VerifiedPhoneNumbers" x WHERE x."VerifiedDialedNumber" = o."DialedNumber")
            AND NOT EXISTS (SELECT 1 FROM public."PhoneNumbers" x WHERE x."DialedNumber" = o."DialedNumber")
            """;

        internal const string NotBulkVS = "lower(btrim(p.\"IngestedFrom\")) <> 'bulkvs'";

        private static string Listed(NumberVisibility visibility, bool byCity)
        {
            var sql = "SELECT p.\"DialedNumber\", p.\"NPA\", p.\"NXX\", p.\"XXXX\", p.\"City\", p.\"State\", p.\"IngestedFrom\", p.\"DateIngested\", p.\"NumberType\", p.\"Purchased\" " +
                "FROM public.\"PhoneNumbers\" p WHERE p.\"DialedNumber\" LIKE @query";

            if (!visibility.BulkVS)
            {
                sql += $" AND {NotBulkVS}";
            }

            if (byCity)
            {
                sql += " AND p.\"City\" = @city";
            }

            // We don't know the city of our own numbers, so they can't match one.
            if (visibility.Spares && !byCity)
            {
                sql += $"""
                     UNION ALL SELECT o."DialedNumber", left(o."DialedNumber", 3)::integer, substr(o."DialedNumber", 4, 3)::integer, right(o."DialedNumber", 4)::integer,
                    '', CASE WHEN left(o."DialedNumber", 3) IN ('206', '253', '360', '425', '509', '564') THEN 'WA' ELSE '' END,
                    '{SpareSource}', o."DateIngested", '', false
                    FROM public."OwnedPhoneNumbers" o WHERE o."DialedNumber" LIKE @query AND {SpareFilter}
                    AND NOT EXISTS (SELECT 1 FROM public."SearchLeadNumberRequests" r WHERE r."DialedNumber" = o."DialedNumber"
                        AND r."Spare" AND r."DateClosed" IS NULL AND r."SearchLeadId" <> @leadId)
                    """;
            }

            return sql;
        }

        // Stars are wildcards for one digit, which is the underscore in PostgreSQL.
        private static string Pattern(string query) => $"%{query.Trim().Replace('*', '_')}%";

        public static async Task<int> CountAsync(string query, string? city, NumberVisibility visibility, Guid leadId, string connectionString)
        {
            var byCity = !string.IsNullOrWhiteSpace(city);
            await using var connection = new NpgsqlConnection(connectionString);

            return await connection
                .ExecuteScalarAsync<int>($"SELECT count(*) FROM ({Listed(visibility, byCity)}) n", new { query = Pattern(query), city, leadId })
                .ConfigureAwait(false);
        }

        public static async Task<IEnumerable<PhoneNumber>> SearchAsync(string query, string? city, string? view, int page, NumberVisibility visibility, Guid leadId, string connectionString)
        {
            var byCity = !string.IsNullOrWhiteSpace(city);
            var order = view switch
            {
                "Sequential" => "\"DialedNumber\"",
                "Location" => "\"City\", \"NumberType\", \"DialedNumber\"",
                _ => "\"NumberType\", \"DialedNumber\"",
            };

            await using var connection = new NpgsqlConnection(connectionString);

            return await connection
                .QueryAsync<PhoneNumber>($"SELECT * FROM ({Listed(visibility, byCity)}) n ORDER BY {order} OFFSET @offset LIMIT @limit",
                new { query = Pattern(query), city, leadId, offset = (Math.Max(page, 1) - 1) * PageSize, limit = PageSize })
                .ConfigureAwait(false);
        }

        public static async Task<IEnumerable<string>> CitiesAsync(string query, NumberVisibility visibility, string connectionString)
        {
            // Our own numbers have no city, so only the listed numbers matter here.
            var listed = Listed(visibility with { Spares = false }, false);
            await using var connection = new NpgsqlConnection(connectionString);

            return await connection
                .QueryAsync<string>($"SELECT DISTINCT \"City\" FROM ({listed}) n WHERE \"City\" <> '' ORDER BY \"City\"", new { query = Pattern(query) })
                .ConfigureAwait(false);
        }

        private static async Task<T[]> CountByAsync<T>(string column, NumberVisibility visibility, string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);

            return [.. await connection
                .QueryAsync<T>($"SELECT p.\"{column}\", COUNT(*) AS Count FROM public.\"PhoneNumbers\" p {(visibility.BulkVS ? string.Empty : $"WHERE {NotBulkVS}")} GROUP BY p.\"{column}\"")
                .ConfigureAwait(false)];
        }

        public static Task<PhoneNumber.CountByProvider[]> CountByProviderAsync(NumberVisibility visibility, string connectionString)
            => CountByAsync<PhoneNumber.CountByProvider>("IngestedFrom", visibility, connectionString);

        public static Task<PhoneNumber.CountNumberType[]> CountByNumberTypeAsync(NumberVisibility visibility, string connectionString)
            => CountByAsync<PhoneNumber.CountNumberType>("NumberType", visibility, connectionString);

        public static Task<PhoneNumber.CountNPA[]> CountByAreaCodeAsync(NumberVisibility visibility, string connectionString)
            => CountByAsync<PhoneNumber.CountNPA>("NPA", visibility, connectionString);

        /// <summary>
        /// Is this a number we could supply ourselves but don't offer to everyone? Then it is not a number to port in,
        /// whoever asks.
        /// </summary>
        public static async Task<bool> IsHeldBackAsync(string dialedNumber, string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);

            return await connection
                .ExecuteScalarAsync<bool>($"SELECT EXISTS (SELECT 1 FROM public.\"PhoneNumbers\" p WHERE p.\"DialedNumber\" = @dialedNumber AND NOT ({NotBulkVS})) " +
                "OR EXISTS (SELECT 1 FROM public.\"OwnedPhoneNumbers\" o WHERE o.\"DialedNumber\" = @dialedNumber AND o.\"Status\" = 'Unassigned' AND o.\"Active\")",
                new { dialedNumber })
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Is this one of our own unassigned numbers, in use or not? Those must never be ordered from a supplier.
        /// </summary>
        public static async Task<bool> IsOwnUnassignedAsync(string dialedNumber, string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);

            return await connection
                .ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM public.\"OwnedPhoneNumbers\" WHERE \"DialedNumber\" = @dialedNumber AND \"Status\" = 'Unassigned' AND \"Active\")",
                new { dialedNumber })
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Is one of our own numbers promised to a lead? False when the requests table isn't there yet.
        /// </summary>
        public static async Task<bool> IsPromisedAsync(string dialedNumber, string connectionString)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);

                return await connection
                    .ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM public.\"SearchLeadNumberRequests\" WHERE \"DialedNumber\" = @dialedNumber AND \"Spare\" AND \"DateClosed\" IS NULL)",
                    new { dialedNumber })
                    .ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable)
            {
                Log.Error("[Leads] SearchLeadDesk.sql has not been run on this database.");
                return false;
            }
        }
    }
}
