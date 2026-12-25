using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Npgsql;

using NumberSearch.DataAccess.Models;
using NumberSearch.Ops.Models;

using Serilog;

namespace NumberSearch.Ops.Controllers
{
    /// <summary>
    /// People who introduced themselves on https://acceleratenetworks.com/Search.
    /// </summary>
    [Authorize]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class LeadsController(OpsConfig opsConfig) : Controller
    {
        // The token goes after the #, so it is never sent to a server when the link is opened and can't end up in a log.
        private const string PrivateLinkPage = "https://acceleratenetworks.com/Search/Private#";
        private readonly string _postgresql = opsConfig.PostgresqlProd;
        private string StaffName => User.Identity?.Name ?? string.Empty;

        [HttpGet("/Leads")]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> Index(string? filter, Guid? lead)
        {
            var result = new LeadsResult
            {
                Filter = filter ?? string.Empty,
                Lead = lead,
                Message = TempData["LeadMessage"] as string ?? string.Empty,
                AlertType = TempData["LeadAlertType"] as string ?? string.Empty,
                PrivateLink = TempData["LeadLinkToken"] is string token ? $"{PrivateLinkPage}{token}" : string.Empty,
                // TempData hands a string that looks like a Guid back as a Guid.
                PrivateLinkFor = Guid.TryParse(TempData["LeadLinkFor"]?.ToString(), out var linkFor) ? linkFor : null,
            };

            try
            {
                var people = await SearchLeadDesk.GetAllAsync(_postgresql);

                result.People = lead is not null
                    ? [.. people.Where(x => x.Leads.Any(y => y.SearchLeadId == lead))]
                    : result.Filter switch
                    {
                        "all" => people,
                        "ordered" => [.. people.Where(x => x.HasOrdered)],
                        "trusted" => [.. people.Where(x => x.Trusted)],
                        "requests" => [.. people.Where(x => x.Requests.Length > 0)],
                        var status when SearchLeadDesk.Statuses.Contains(status) => [.. people.Where(x => x.Status == status)],
                        _ => [.. people.Where(x => x.NeedsWork)],
                    };
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedTable)
            {
                Log.Error("[Leads] {Message}", ex.MessageText);
                result.Message = "The database isn't ready for this page. Run NumberSearch.DataAccess/SearchLeadDesk.sql first.";
                result.AlertType = "alert-danger";
            }

            return View("Index", result);
        }

        [HttpPost("/Leads/{id:guid}/Status")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveStatus(Guid id, [FromForm] string status, [FromForm] string? notes, string? filter, Guid? lead)
        {
            notes = notes?.Trim() ?? string.Empty;

            if (!SearchLeadDesk.Statuses.Contains(status) || notes.Length > SearchLeadDesk.MaximumNotesLength)
            {
                return BadRequest("Unknown status, or the notes are too long.");
            }

            var saved = await SearchLeadDesk.SaveStatusAsync(id, status, notes, StaffName, DateTime.Now, _postgresql);
            return Done(id, filter, lead, saved, $"Saved as {status}.", "Failed to save the status and notes.");
        }

        [HttpPost("/Leads/{id:guid}/Trust")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Trust(Guid id, string? filter, Guid? lead)
        {
            var saved = await SearchLeadDesk.TrustAsync(id, StaffName, DateTime.Now, _postgresql);
            Log.Information("[Leads] {Name} trusted lead {SearchLeadId}: {Saved}.", StaffName, id, saved);
            return Done(id, filter, lead, saved, "This lead is trusted now. The browser that sent the form sees more numbers on its next search.", "This lead was already trusted or doesn't exist.");
        }

        [HttpPost("/Leads/{id:guid}/RemoveTrust")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveTrust(Guid id, string? filter, Guid? lead)
        {
            var saved = await SearchLeadDesk.RemoveTrustAsync(id, StaffName, DateTime.Now, _postgresql);
            Log.Information("[Leads] {Name} removed the trust of lead {SearchLeadId}: {Saved}.", StaffName, id, saved);
            return Done(id, filter, lead, saved, "This lead is not trusted anymore, and its private link stopped working.", "This lead wasn't trusted.");
        }

        [HttpPost("/Leads/{id:guid}/Link")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateLink(Guid id, string? filter, Guid? lead)
        {
            var token = await SearchLeadDesk.CreateLinkAsync(id, StaffName, DateTime.Now, _postgresql);
            Log.Information("[Leads] {Name} made a private link for lead {SearchLeadId}: {Saved}.", StaffName, id, token is not null);

            if (token is not null)
            {
                // Kept in the encrypted TempData cookie, so reloading the page neither shows it again nor makes a new one.
                TempData["LeadLinkToken"] = token;
                TempData["LeadLinkFor"] = id.ToString();
            }

            return Done(id, filter, lead, token is not null, "Copy the private link now, it is only shown once. An older link for this lead stopped working.", "Trust this lead before making a private link.");
        }

        [HttpPost("/Leads/{id:guid}/RevokeLink")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RevokeLink(Guid id, string? filter, Guid? lead)
        {
            var saved = await SearchLeadDesk.RevokeLinkAsync(id, _postgresql);
            Log.Information("[Leads] {Name} revoked the private link of lead {SearchLeadId}: {Saved}.", StaffName, id, saved);
            return Done(id, filter, lead, saved, "The private link stopped working, also for browsers that already opened it.", "This lead had no private link.");
        }

        [HttpPost("/Leads/Requests/{id:guid}/Close")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CloseRequest(Guid id, string? filter, Guid? lead)
        {
            var saved = await SearchLeadDesk.CloseRequestAsync(id, StaffName, DateTime.Now, _postgresql);
            return Done(null, filter, lead, saved, "Closed the request.", "That request was already closed.");
        }

        private RedirectResult Done(Guid? id, string? filter, Guid? lead, bool saved, string success, string failure)
        {
            TempData["LeadMessage"] = saved ? $"✅ {success}" : $"❌ {failure}";
            TempData["LeadAlertType"] = saved ? "alert-success" : "alert-warning";
            var url = Url.Action(nameof(Index), new { filter = string.IsNullOrWhiteSpace(filter) ? null : filter, lead }) ?? "/Leads";
            return Redirect(id is null ? url : $"{url}#lead-{id}");
        }
    }
}
