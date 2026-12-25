namespace NumberSearch.Mvc.Models
{
    /// <summary>
    /// Decides which pages Microsoft Clarity may record. Anything not listed here is never recorded,
    /// so a new page stays out until someone adds it. Keep out every page that shows or asks for customer
    /// details: cart, orders, new client forms, porting, number lookup, number search and internet service.
    /// </summary>
    public static partial class ClarityPages
    {
        private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
        {
            "Home/Index", "Home/About", "Home/CallTracking", "Home/Careers", "Home/Features",
            "Home/Privacy", "Home/Support", "Home/Terms",
            "Services/Index", "Services/Additional",
            "Hardware/Index", "Hardware/IndexAlternate", "Hardware/SpecificProduct",
            "Blog/Index",
            "Phones/ANMobile", "Phones/DP720", "Phones/DP722", "Phones/DP730", "Phones/GRP2612", "Phones/GRP2615",
            "Phones/GXP2135", "Phones/GXP2170", "Phones/Linphone", "Phones/T54W", "Phones/WebTexting",
        };

        [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9]{6,20}\z")]
        private static partial System.Text.RegularExpressions.Regex ProjectIdPattern();

        /// <summary>
        /// The query string is checked in wwwroot/js/clarity.js, because some of these pages come from the output
        /// cache and the server does not see every address they are shown under.
        /// </summary>
        public static bool MayRecord(string? projectId, string method, RouteValueDictionary route)
        {
            return projectId is not null
                && ProjectIdPattern().IsMatch(projectId)
                && HttpMethods.IsGet(method)
                && !route.ContainsKey("id")
                && Allowed.Contains($"{route["controller"]}/{route["action"]}");
        }
    }
}
