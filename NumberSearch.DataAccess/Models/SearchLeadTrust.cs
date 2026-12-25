using Dapper;

using Npgsql;

using Serilog;

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess.Models
{
    /// <summary>
    /// Whether staff trust a lead. Trust belongs to one submission of the Search page form. Submitting the form again,
    /// even with the same email address and phone number, makes a new lead that nobody trusts yet.
    /// </summary>
    public class SearchLeadTrust
    {
        public Guid SearchLeadId { get; set; }
        public bool Trusted { get; set; }
        public string LinkTokenHash { get; set; } = string.Empty;

        /// <summary>
        /// May a browser session see what this lead may see?
        /// </summary>
        /// <param name="trust"> The lead's current row, or null when it could not be read. </param>
        /// <param name="sessionLeadId"> The lead held by the browser session. </param>
        /// <param name="sessionLinkHash"> Set when the session got the lead from a private link instead of the form. It stops working when that link is replaced or revoked. </param>
        public static bool Allows(SearchLeadTrust? trust, Guid sessionLeadId, string? sessionLinkHash)
        {
            if (trust is null || !trust.Trusted || sessionLeadId == Guid.Empty || trust.SearchLeadId != sessionLeadId)
            {
                return false;
            }

            return string.IsNullOrEmpty(sessionLinkHash) || string.Equals(trust.LinkTokenHash, sessionLinkHash, StringComparison.Ordinal);
        }

        /// <summary>
        /// 256 random bits, safe to put in a link.
        /// </summary>
        public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        public static bool LooksLikeToken(string? token) => token?.Length is 64 && token.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

        /// <summary>
        /// Checked in the database on every search, so removing trust works at once. Anything that goes wrong means not trusted.
        /// </summary>
        public static async Task<bool> IsTrustedAsync(Guid sessionLeadId, string? sessionLinkHash, string connectionString)
        {
            if (sessionLeadId == Guid.Empty)
            {
                return false;
            }

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);

                var trust = await connection
                    .QueryFirstOrDefaultAsync<SearchLeadTrust>("SELECT \"SearchLeadId\", \"Trusted\", \"LinkTokenHash\" FROM public.\"SearchLeads\" WHERE \"SearchLeadId\" = @sessionLeadId", new { sessionLeadId })
                    .ConfigureAwait(false);

                return Allows(trust, sessionLeadId, sessionLinkHash);
            }
            catch (Exception ex)
            {
                Log.Error("[Leads] Failed to check whether lead {SearchLeadId} is trusted. {Message}", sessionLeadId, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Find the trusted lead a private link belongs to. Null when the link is wrong, replaced, revoked or its lead lost its trust.
        /// </summary>
        public static async Task<SearchLead?> GetLeadByTokenAsync(string? token, string connectionString)
        {
            if (!LooksLikeToken(token))
            {
                return null;
            }

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);

                var searchLeadId = await connection
                    .QueryFirstOrDefaultAsync<Guid?>("SELECT \"SearchLeadId\" FROM public.\"SearchLeads\" WHERE \"LinkTokenHash\" = @hash AND \"LinkTokenHash\" <> '' AND \"Trusted\"", new { hash = HashToken(token!) })
                    .ConfigureAwait(false);

                return searchLeadId is null ? null : await SearchLead.GetAsync(searchLeadId.Value, connectionString).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Only the message: it never contains the parameters.
                Log.Error("[Leads] Failed to look up a private link. {Message}", ex.Message);
                return null;
            }
        }
    }
}
