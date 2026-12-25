using Dapper;

using Npgsql;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace NumberSearch.DataAccess.Models
{
    /// <summary>
    /// One submission of the Search page form with what staff recorded about it.
    /// </summary>
    public class SearchLeadDetail : SearchLead
    {
        public string Status { get; set; } = SearchLeadDesk.New;
        public string StaffNotes { get; set; } = string.Empty;
        public string StatusUpdatedBy { get; set; } = string.Empty;
        public DateTime? DateStatusUpdated { get; set; }
        public bool Trusted { get; set; }
        public string TrustedBy { get; set; } = string.Empty;
        public DateTime? DateTrusted { get; set; }
        public string TrustRemovedBy { get; set; } = string.Empty;
        public DateTime? DateTrustRemoved { get; set; }
        public bool HasLink { get; set; }
        public string LinkCreatedBy { get; set; } = string.Empty;
        public DateTime? DateLinkCreated { get; set; }
    }

    public class SearchLeadSearch
    {
        public Guid SearchLeadId { get; set; }
        public string Query { get; set; } = string.Empty;
        public int Times { get; set; }
        public DateTime LastSearched { get; set; }
    }

    public class SearchLeadItem
    {
        public Guid SearchLeadId { get; set; }
        public string ProductType { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public DateTime DateAddedToCart { get; set; }
    }

    public class SearchLeadOrder
    {
        public Guid OrderId { get; set; }
        public string? Email { get; set; }
        public string? ContactPhoneNumber { get; set; }
        public string? BusinessName { get; set; }
        public DateTime DateSubmitted { get; set; }
        public bool Quote { get; set; }
    }

    /// <summary>
    /// Every submission that shares an email address or a phone number.
    /// </summary>
    public class SearchLeadPerson
    {
        /// <summary> Newest first, never empty. </summary>
        public SearchLeadDetail[] Leads { get; set; } = [];
        public SearchLeadSearch[] Searches { get; set; } = [];
        public SearchLeadItem[] Items { get; set; } = [];
        public SearchLeadNumberRequest[] Requests { get; set; } = [];
        public SearchLeadOrder[] Orders { get; set; } = [];

        public SearchLeadDetail Latest => Leads[0];
        private SearchLeadDetail? LastUpdated => Leads.Where(x => x.DateStatusUpdated is not null).MaxBy(x => x.DateStatusUpdated);

        /// <summary>
        /// What staff last set for this person. Someone who comes back after we won or lost them is new again.
        /// </summary>
        public string Status => LastUpdated is not { } last ? SearchLeadDesk.New
            : last.Status is SearchLeadDesk.Won or SearchLeadDesk.Lost && Latest.DateSubmitted > last.DateStatusUpdated ? SearchLeadDesk.New
            : last.Status;
        public string Notes => LastUpdated?.StaffNotes ?? string.Empty;
        public string UpdatedBy => LastUpdated?.StatusUpdatedBy ?? string.Empty;
        public DateTime? DateUpdated => LastUpdated?.DateStatusUpdated;

        /// <summary> A quote is not an order yet. </summary>
        public bool HasOrdered => Orders.Any(x => !x.Quote);
        public bool Trusted => Leads.Any(x => x.Trusted);
        public bool IsOpen => Status is not (SearchLeadDesk.Won or SearchLeadDesk.Lost or SearchLeadDesk.Spam);

        /// <summary> Someone waiting on a number stays on the list, even if they ordered before. </summary>
        public bool NeedsWork => (IsOpen && !HasOrdered) || Requests.Length > 0;
    }

    /// <summary>
    /// The Leads page in Ops. Needs SearchLeadDesk.sql.
    /// </summary>
    public static class SearchLeadDesk
    {
        public const string New = "New";
        public const string Contacted = "Contacted";
        public const string Quoted = "Quoted";
        public const string Won = "Won";
        public const string Lost = "Lost";
        public const string Spam = "Spam";
        public static readonly string[] Statuses = [New, Contacted, Quoted, Won, Lost, Spam];
        public const int MaximumNotesLength = 10000;

        public static string EmailKey(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

        /// <summary> The last ten digits, or blank when there are fewer. </summary>
        public static string PhoneKey(string? phone)
        {
            var digits = new string([.. (phone ?? string.Empty).Where(char.IsAsciiDigit)]);
            return digits.Length < 10 ? string.Empty : digits[^10..];
        }

        /// <summary>
        /// Put submissions that share an email address or a phone number together, newest person first.
        /// </summary>
        public static SearchLeadPerson[] Group(IEnumerable<SearchLeadDetail> leads, IEnumerable<SearchLeadSearch> searches,
            IEnumerable<SearchLeadItem> items, IEnumerable<SearchLeadNumberRequest> requests, IEnumerable<SearchLeadOrder> orders)
        {
            var parents = new Dictionary<string, string>();

            string Root(string key)
            {
                while (parents.TryGetValue(key, out var parent) && parent != key)
                {
                    key = parent;
                }
                return key;
            }

            static string[] Keys(string? email, string? phone) => [.. new[] { $"e:{EmailKey(email)}", $"p:{PhoneKey(phone)}" }.Where(x => x.Length > 2)];
            static string[] LeadKeys(SearchLeadDetail lead) => [$"l:{lead.SearchLeadId}", .. Keys(lead.Email, lead.ContactPhoneNumber)];

            var all = leads.OrderByDescending(x => x.DateSubmitted).ToArray();

            foreach (var lead in all)
            {
                var keys = LeadKeys(lead);
                foreach (var key in keys)
                {
                    parents.TryAdd(key, key);
                    parents[Root(key)] = Root(keys[0]);
                }
            }

            var searchesByLead = searches.ToLookup(x => x.SearchLeadId);
            var itemsByLead = items.ToLookup(x => x.SearchLeadId);
            var requestsByLead = requests.ToLookup(x => x.SearchLeadId);
            var ordersByPerson = orders
                .SelectMany(order => Keys(order.Email, order.ContactPhoneNumber).Where(parents.ContainsKey).Select(Root).Distinct().Select(root => (root, order)))
                .ToLookup(x => x.root, x => x.order);

            return [.. all.GroupBy(x => Root($"l:{x.SearchLeadId}")).Select(person => new SearchLeadPerson
            {
                Leads = [.. person],
                Searches = [.. person.SelectMany(x => searchesByLead[x.SearchLeadId])
                    // What they typed on the form is only logged as a search once they get past it.
                    .Concat(person.Where(x => !string.IsNullOrWhiteSpace(x.Query)).Select(x => new SearchLeadSearch { Query = x.Query, LastSearched = x.DateSubmitted }))
                    .GroupBy(x => x.Query.Trim())
                    .Select(x => new SearchLeadSearch { Query = x.Key, Times = x.Sum(y => y.Times), LastSearched = x.Max(y => y.LastSearched) })
                    .OrderByDescending(x => x.LastSearched)],
                Items = [.. person.SelectMany(x => itemsByLead[x.SearchLeadId]).OrderByDescending(x => x.DateAddedToCart)],
                Requests = [.. person.SelectMany(x => requestsByLead[x.SearchLeadId]).OrderByDescending(x => x.DateRequested)],
                Orders = [.. ordersByPerson[person.Key].OrderByDescending(x => x.DateSubmitted)],
            })];
        }

        public static async Task<SearchLeadPerson[]> GetAllAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);

            var leads = await connection.QueryAsync<SearchLeadDetail>("SELECT *, \"LinkTokenHash\" <> '' AS \"HasLink\" FROM public.\"SearchLeads\"").ConfigureAwait(false);

            var searches = await connection.QueryAsync<SearchLeadSearch>("SELECT \"SearchLeadId\", \"Query\", count(*)::integer AS \"Times\", max(\"DateSearched\") AS \"LastSearched\" " +
                "FROM public.\"SearchQueries\" WHERE \"SearchLeadId\" IS NOT NULL GROUP BY \"SearchLeadId\", \"Query\"").ConfigureAwait(false);

            var items = await connection.QueryAsync<SearchLeadItem>("SELECT i.\"SearchLeadId\", i.\"ProductType\", i.\"Quantity\", i.\"DateAddedToCart\", " +
                "coalesce(nullif(p.\"Name\", ''), nullif(s.\"Name\", ''), nullif(c.\"Name\", ''), i.\"ProductIdentifier\") AS \"Name\" " +
                "FROM public.\"SearchLeadCartItems\" i " +
                "LEFT JOIN public.\"Products\" p ON i.\"ProductType\" = 'Product' AND p.\"ProductId\"::text = lower(i.\"ProductIdentifier\") " +
                "LEFT JOIN public.\"Services\" s ON i.\"ProductType\" = 'Service' AND s.\"ServiceId\"::text = lower(i.\"ProductIdentifier\") " +
                "LEFT JOIN public.\"Coupons\" c ON i.\"ProductType\" = 'Coupon' AND c.\"CouponId\"::text = lower(i.\"ProductIdentifier\") " +
                "WHERE i.\"SearchLeadId\" IS NOT NULL").ConfigureAwait(false);

            var requests = await connection.QueryAsync<SearchLeadNumberRequest>("SELECT * FROM public.\"SearchLeadNumberRequests\" WHERE \"DateClosed\" IS NULL").ConfigureAwait(false);

            var orders = await connection.QueryAsync<SearchLeadOrder>("SELECT \"OrderId\", \"Email\", \"ContactPhoneNumber\", \"BusinessName\", \"DateSubmitted\", coalesce(\"Quote\", false) AS \"Quote\" FROM public.\"Orders\"").ConfigureAwait(false);

            return Group(leads, searches, items, requests, orders);
        }

        private static async Task<bool> UpdateAsync(string sql, object values, string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            return await connection.ExecuteAsync(sql, values).ConfigureAwait(false) == 1;
        }

        public static Task<bool> SaveStatusAsync(Guid searchLeadId, string status, string notes, string by, DateTime now, string connectionString)
            => UpdateAsync("UPDATE public.\"SearchLeads\" SET \"Status\" = @status, \"StaffNotes\" = @notes, \"StatusUpdatedBy\" = @by, \"DateStatusUpdated\" = @now WHERE \"SearchLeadId\" = @searchLeadId",
                new { searchLeadId, status, notes, by, now }, connectionString);

        public static Task<bool> TrustAsync(Guid searchLeadId, string by, DateTime now, string connectionString)
            => UpdateAsync("UPDATE public.\"SearchLeads\" SET \"Trusted\" = true, \"TrustedBy\" = @by, \"DateTrusted\" = @now WHERE \"SearchLeadId\" = @searchLeadId AND NOT \"Trusted\"",
                new { searchLeadId, by, now }, connectionString);

        /// <summary>
        /// Takes the private link away too, so trusting the lead again later doesn't bring an old link back.
        /// </summary>
        public static Task<bool> RemoveTrustAsync(Guid searchLeadId, string by, DateTime now, string connectionString)
            => UpdateAsync("UPDATE public.\"SearchLeads\" SET \"Trusted\" = false, \"TrustRemovedBy\" = @by, \"DateTrustRemoved\" = @now, \"LinkTokenHash\" = '' WHERE \"SearchLeadId\" = @searchLeadId AND \"Trusted\"",
                new { searchLeadId, by, now }, connectionString);

        /// <summary>
        /// Make a private link for a trusted lead, replacing the one it had. Returns the token, which can't be read again, or null when the lead isn't trusted.
        /// </summary>
        public static async Task<string?> CreateLinkAsync(Guid searchLeadId, string by, DateTime now, string connectionString)
        {
            var token = SearchLeadTrust.NewToken();
            var saved = await UpdateAsync("UPDATE public.\"SearchLeads\" SET \"LinkTokenHash\" = @hash, \"LinkCreatedBy\" = @by, \"DateLinkCreated\" = @now WHERE \"SearchLeadId\" = @searchLeadId AND \"Trusted\"",
                new { searchLeadId, hash = SearchLeadTrust.HashToken(token), by, now }, connectionString).ConfigureAwait(false);
            return saved ? token : null;
        }

        public static Task<bool> RevokeLinkAsync(Guid searchLeadId, string connectionString)
            => UpdateAsync("UPDATE public.\"SearchLeads\" SET \"LinkTokenHash\" = '' WHERE \"SearchLeadId\" = @searchLeadId AND \"LinkTokenHash\" <> ''", new { searchLeadId }, connectionString);

        public static Task<bool> CloseRequestAsync(Guid requestId, string by, DateTime now, string connectionString)
            => UpdateAsync("UPDATE public.\"SearchLeadNumberRequests\" SET \"DateClosed\" = @now, \"ClosedBy\" = @by WHERE \"SearchLeadNumberRequestId\" = @requestId AND \"DateClosed\" IS NULL",
                new { requestId, by, now }, connectionString);
    }
}
