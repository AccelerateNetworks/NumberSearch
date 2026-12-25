using NumberSearch.DataAccess.Models;
using NumberSearch.Mvc.Controllers;

namespace NumberSearch.Mvc.Models
{
    /// <summary>
    /// Who is searching, as far as this browser session can prove it.
    /// </summary>
    /// <param name="SearchLeadId"> The lead this session introduced itself as, or got from a private link. Empty when there is none. </param>
    /// <param name="StaffLink"> The session used the bypass token that staff hand out. </param>
    /// <param name="Trusted"> Staff trust this exact lead right now. </param>
    public readonly record struct SearchVisitor(Guid SearchLeadId, bool StaffLink, bool Trusted)
    {
        public NumberVisibility Visibility => Trusted ? NumberVisibility.TrustedLead : StaffLink ? NumberVisibility.StaffLink : NumberVisibility.Everyone;

        /// <summary>
        /// Reads the trust from the database every time, so removing it works at once.
        /// </summary>
        public static async Task<SearchVisitor> LoadAsync(HttpContext httpContext, string connectionString)
        {
            await httpContext.Session.LoadAsync();

            var staffLink = string.Equals(httpContext.Session.GetString(SearchController.SearchLeadBypassSessionKey), bool.TrueString, StringComparison.OrdinalIgnoreCase);

            if (!Guid.TryParse(httpContext.Session.GetString(SearchController.SearchLeadSessionKey), out var searchLeadId) || searchLeadId == Guid.Empty)
            {
                return new(Guid.Empty, staffLink, false);
            }

            var linkHash = httpContext.Session.GetString(SearchController.SearchLeadLinkSessionKey);
            return new(searchLeadId, staffLink, await SearchLeadTrust.IsTrustedAsync(searchLeadId, linkHash, connectionString));
        }
    }
}
