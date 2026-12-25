using Dapper;

using Npgsql;

using Serilog;

using System;
using System.Net;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess.Models
{
    /// <summary>
    /// Tells support about a new Search page lead, at most once a day per person.
    /// </summary>
    public static class SearchLeadNotification
    {
        public const string OpsLeads = "https://ops.acceleratenetworks.com/Leads";
        public const string DefaultRecipient = "support@acceleratenetworks.com";

        /// <summary>
        /// Everything in here was typed by a visitor, so all of it is encoded.
        /// </summary>
        public static Email Build(SearchLead lead, string? recipient)
        {
            static string Encode(string? value) => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(value) ? "(blank)" : value.Trim());

            var name = new string([.. lead.Name.Where(x => !char.IsControl(x))]).Trim();
            name = name.Length > 80 ? name[..80] : name;

            return new Email
            {
                PrimaryEmailAddress = string.IsNullOrWhiteSpace(recipient) ? DefaultRecipient : recipient,
                Subject = $"New lead from the Search page: {name}",
                MessageBody = $"""
                    Name: {Encode(lead.Name)}<br />
                    Phone: {Encode(lead.ContactPhoneNumber)}<br />
                    Email: {Encode(lead.Email)}<br />
                    Searched for: {Encode(lead.Query)}<br />
                    <br />
                    <a href='{OpsLeads}?lead={lead.SearchLeadId}'>Open this lead in Ops</a>
                    """,
            };
        }

        /// <summary>
        /// Mark the lead as reported unless the same person was reported in the last 24 hours. The lock makes two
        /// submissions at the same moment take turns.
        /// </summary>
        public static async Task<bool> ClaimAsync(SearchLead lead, DateTime now, string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);

            await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext('SearchLeadNotification'))", transaction: transaction).ConfigureAwait(false);

            var claimed = await connection.ExecuteAsync("UPDATE public.\"SearchLeads\" SET \"DateNotified\" = @now WHERE \"SearchLeadId\" = @SearchLeadId AND NOT \"Blocked\" AND \"DateNotified\" IS NULL " +
                "AND NOT EXISTS (SELECT 1 FROM public.\"SearchLeads\" o WHERE o.\"DateNotified\" > @since AND (lower(btrim(o.\"Email\")) = @email OR o.\"ContactPhoneNumber\" = @ContactPhoneNumber))",
                new { lead.SearchLeadId, lead.ContactPhoneNumber, email = SearchLeadDesk.EmailKey(lead.Email), now, since = now.AddHours(-24) }, transaction).ConfigureAwait(false);

            await transaction.CommitAsync().ConfigureAwait(false);
            return claimed == 1;
        }

        /// <summary>
        /// Never throws. When the mail can't be sent the claim is given back, so the person's next submission is reported.
        /// </summary>
        public static async Task<bool> SendAsync(SearchLead lead, string? recipient, Func<Email, Task<bool>> send, string connectionString)
        {
            try
            {
                if (lead.Blocked || !await ClaimAsync(lead, DateTime.Now, connectionString).ConfigureAwait(false))
                {
                    return false;
                }

                var sent = false;
                try
                {
                    sent = await send(Build(lead, recipient)).ConfigureAwait(false);
                }
                finally
                {
                    if (!sent)
                    {
                        Log.Error("[Leads] Failed to email support about lead {SearchLeadId}.", lead.SearchLeadId);
                        await using var connection = new NpgsqlConnection(connectionString);
                        await connection.ExecuteAsync("UPDATE public.\"SearchLeads\" SET \"DateNotified\" = NULL WHERE \"SearchLeadId\" = @SearchLeadId", new { lead.SearchLeadId }).ConfigureAwait(false);
                    }
                }

                return sent;
            }
            catch (Exception ex)
            {
                Log.Error("[Leads] Failed to report lead {SearchLeadId}. {Message}", lead.SearchLeadId, ex.Message);
                return false;
            }
        }
    }
}
