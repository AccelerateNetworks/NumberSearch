using NumberSearch.DataAccess.Models;

namespace NumberSearch.Mvc.Models
{
    public class SearchResults
    {
        public string Query { get; set; } = string.Empty;
        public string CleanQuery { get; set; } = string.Empty;
        public int NumberOfResults { get; set; }
        public string View { get; set; } = string.Empty;
        public int Page { get; set; }
        public string Message { get; set; } = string.Empty;
        public string AlertType { get; set; } = string.Empty;
        public string City { get; set; } = string.Empty;
        public string[] Cities { get; set; } = [];
        public PhoneNumber[] PhoneNumbers { get; set; } = [];
        /// <summary> Numbers this visitor asked for and we haven't dealt with yet. </summary>
        public HashSet<string> Requested { get; set; } = [];
        public Cart Cart { get; set; } = new();
        public bool ShowIntroduction { get; set; }
        public string IntroductionMessage { get; set; } = string.Empty;
        public SearchLeadForm Introduction { get; set; } = new();
        public bool Blocked { get; set; }
    }
}
