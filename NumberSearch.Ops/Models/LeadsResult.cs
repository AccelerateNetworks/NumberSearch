using NumberSearch.DataAccess.Models;

namespace NumberSearch.Ops.Models
{
    public class LeadsResult
    {
        public SearchLeadPerson[] People { get; set; } = [];
        public string Filter { get; set; } = string.Empty;
        public Guid? Lead { get; set; }
        public string Message { get; set; } = string.Empty;
        public string AlertType { get; set; } = string.Empty;
        /// <summary> Shown once, right after it was made. </summary>
        public string PrivateLink { get; set; } = string.Empty;
        public Guid? PrivateLinkFor { get; set; }
    }
}
