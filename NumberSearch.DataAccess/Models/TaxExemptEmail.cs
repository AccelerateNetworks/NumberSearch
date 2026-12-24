using Dapper;

using NumberSearch.DataAccess.InvoiceNinja;

using Npgsql;

using Serilog;

using System;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess
{
    /// <summary>
    /// A customer whose orders are never charged sales tax, matched by the order's email address.
    /// Rows are added by hand with psql, see TaxExemptEmails.sql.
    /// </summary>
    public class TaxExemptEmail
    {
        public string Email { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public DateTime DateAdded { get; set; }

        /// <summary>
        /// Find the exemption for an email address, ignoring case and surrounding spaces.
        /// Returns null when there is none, or when the lookup fails, so the order is taxed as usual.
        /// </summary>
        public static async Task<TaxExemptEmail?> GetByEmailAsync(string? email, string connectionString)
        {
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(connectionString))
            {
                return null;
            }

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);

                return await connection
                    .QueryFirstOrDefaultAsync<TaxExemptEmail>("SELECT \"Email\", \"Reason\", \"Notes\", \"DateAdded\" FROM public.\"TaxExemptEmails\" " +
                    "WHERE \"Email\" = lower(btrim(@Email))",
                    new { Email = email })
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Tax] Failed to look up the tax exemption for {Email}.", email);
                return null;
            }
        }

        /// <summary>
        /// The zero tax rate put on the invoices of an exempt customer. Its name says why, so it can't be mistaken for the "None" fallback.
        /// </summary>
        public TaxRateDatum ToTaxRate() => new()
        {
            name = $"Tax Exempt - {(string.IsNullOrWhiteSpace(Reason) ? "Reseller permit on file" : Reason.Trim())}",
            rate = 0M
        };
    }
}
