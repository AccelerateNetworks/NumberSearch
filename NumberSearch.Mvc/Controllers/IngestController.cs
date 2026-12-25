using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

using NumberSearch.DataAccess;
using NumberSearch.DataAccess.Models;
using NumberSearch.Mvc.Models;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using ZLinq;

namespace NumberSearch.Mvc.Controllers
{
    [ApiExplorerSettings(IgnoreApi = true)]
    public class IngestController(MvcConfiguration mvcConfiguration) : Controller
    {
        private readonly string _postgresql = mvcConfiguration.PostgresqlProd;

        [HttpGet]
        // Not cached: what it shows depends on the visitor.
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> IndexAsync()
        {
            var ingests = await IngestStatistics.GetAllAsync(_postgresql);
            var fpc = await IngestStatistics.GetAllFirstComAsync(_postgresql);
            var fpcPriority = await IngestStatistics.GetAllFirstComPriorityAsync(_postgresql);
            var bulkVS = await IngestStatistics.GetAllBulkVSAsync(_postgresql);
            var bulkVSPriority = await IngestStatistics.GetAllBulkVSPriorityAsync(_postgresql);
            var visibility = (await SearchVisitor.LoadAsync(HttpContext, _postgresql)).Visibility;
            var currentState = await NumberInventory.CountByProviderAsync(visibility, _postgresql);
            var numberTypeCounts = await NumberInventory.CountByNumberTypeAsync(visibility, _postgresql);
            var numbersByAreaCode = await NumberInventory.CountByAreaCodeAsync(visibility, _postgresql);
            var npasOwned = await PhoneNumber.GetCountAllAreaCodeOwnedNumber(_postgresql);
            var npasBulkVS = visibility.BulkVS ? await PhoneNumber.GetCountAllAreaCodeBulkVS(_postgresql) : [];
            var npasFPC = await PhoneNumber.GetCountAllAreaCodeFPC(_postgresql);

            if (!visibility.BulkVS)
            {
                ingests = ingests.Where(x => !x.IngestedFrom.StartsWith("BulkVS", StringComparison.OrdinalIgnoreCase));
                bulkVS = [];
                bulkVSPriority = [];
            }

            ConcurrentBag<PhoneNumber.CountNPA> priority = [];
            Parallel.ForEach(AreaCode.Priority, code =>
            {
                var match = numbersByAreaCode.AsValueEnumerable().FirstOrDefault(x => x.NPA == $"{code}");
                priority.Add(new PhoneNumber.CountNPA { NPA = $"{code}", Count = match?.Count ?? 0 });
            });

            var total = 0;
            foreach (var item in numberTypeCounts)
            {
                total += item.Count;
            }

            return View("Index", new IngestResults
            {
                Ingests = [.. ingests],
                FirstPointComIngest = [.. fpc],
                FirstPointComPriorityIngest = [.. fpcPriority],
                BulkVSIngest = [.. bulkVS],
                BulkVSPriorityIngest = [.. bulkVSPriority],
                CurrentState = currentState,
                AreaCodes = numbersByAreaCode,
                PriorityAreaCodes = [.. priority],
                OwnedAreaCodes = [.. npasOwned],
                BulkVSAreaCodes = [.. npasBulkVS],
                FirstPointComAreaCodes = [.. npasFPC],
                TotalPhoneNumbers = total,
                TotalExecutiveNumbers = numberTypeCounts.AsValueEnumerable().Where(x => x.NumberType == "Executive").Select(x => x.Count).FirstOrDefault(),
                TotalPremiumNumbers = numberTypeCounts.AsValueEnumerable().Where(x => x.NumberType == "Premium").Select(x => x.Count).FirstOrDefault(),
                TotalStandardNumbers = numberTypeCounts.AsValueEnumerable().Where(x => x.NumberType == "Standard").Select(x => x.Count).FirstOrDefault(),
                TotalTollFreeNumbers = numberTypeCounts.AsValueEnumerable().Where(x => x.NumberType == "Tollfree").Select(x => x.Count).FirstOrDefault(),
            });
        }

        [HttpGet]
        [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = 30)]
        public async Task<IActionResult> SalesDashboardAsync()
        {
            var orders = await Order.GetAllAsync(_postgresql);

            return View("Sales", new SalesDashboard
            {
                Orders = [.. orders],
            });
        }
    }
}