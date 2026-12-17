using Flurl.Http;

using Serilog;

namespace NumberSearch.DataAccess.PortControl
{
    /// <summary>
    /// A number in a SPID's NPAC inventory at porting.com (PortControl).
    /// </summary>
    public readonly record struct InventoryNumber(string phoneNumber, string spId, string status, string lrn, string state, string lata, string rateCenter, string providerName, DateTime? activityDate);

    public readonly record struct InventoryPage(InventoryNumber[] rows, int totalRows);

    public static class Inventory
    {
        /// <summary>
        /// Every number porting.com lists for this SPID. The account also holds other SPIDs, so the
        /// tenant header is always sent and rows for any other SPID are dropped.
        /// Returns an empty array on any failure so callers can tell "no data" from "no numbers".
        /// https://api.porting.com/swagger/index.html  GET /api/inventory/getnumbersbyspid
        /// </summary>
        public static async Task<InventoryNumber[]> GetBySpidAsync(string spid, ReadOnlyMemory<char> accessToken, int pageSize = 100, int maxPages = 500)
        {
            List<InventoryNumber> all = [];
            int fetched = 0, totalRows = -1;
            try
            {
                for (int page = 1; page <= maxPages; page++)
                {
                    string route = $"https://api.porting.com/api/inventory/getnumbersbyspid?pageNumber={page}&pageSize={pageSize}";
                    var result = await route
                        .WithOAuthBearerToken(accessToken.ToString())
                        .WithHeader("X-PortControl-Tenant", spid)
                        .GetJsonAsync<InventoryPage>();
                    if (result.rows is null || result.rows.Length == 0)
                    {
                        break;
                    }
                    totalRows = result.totalRows;
                    fetched += result.rows.Length;
                    all.AddRange(result.rows.Where(x => x.spId == spid));
                    if (fetched >= totalRows || result.rows.Length < pageSize)
                    {
                        break;
                    }
                }
                // A short or partial list would get the missing numbers swept to Cancelled: treat it as a failure.
                if (fetched != totalRows)
                {
                    Log.Error("[PortControl] Inventory for {Spid} returned {Fetched} of {Total} rows; ignoring it.", spid, fetched, totalRows);
                    return [];
                }
                return [.. all];
            }
            catch (FlurlHttpException ex)
            {
                Log.Error("[PortControl] Inventory for {Spid} failed: {Status} {Message}", spid, ex.StatusCode, await ex.GetResponseStringAsync());
                return [];
            }
        }
    }
}
