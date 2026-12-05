using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

using System.Diagnostics;

namespace NumberSearch.Mvc.Controllers
{
    [ApiExplorerSettings(IgnoreApi = true)]
    public class HomeController : Controller
    {
        public HomeController()
        {
        }

        [HttpGet]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        public IActionResult Index()
        {
            return View();
        }

        [HttpGet("Home/Privacy")]
        [HttpGet("Privacy")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult Privacy()
        {
            return View();
        }

        [HttpGet("Home/Terms")]
        [HttpGet("Terms")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult Terms()
        {
            return View();
        }

        [HttpGet]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        public IActionResult Order()
        {
            return View();
        }

        [HttpGet("Home/Support")]
        [HttpGet("Support")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult Support()
        {
            return View();
        }

        [HttpGet("Home/About")]
        [HttpGet("About")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult About()
        {
            return View();
        }

        [HttpGet("Home/Features")]
        [HttpGet("Features")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult Features()
        {
            return View();
        }

        [HttpGet("Home/CallTracking")]
        [HttpGet("CallTracking")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult CallTracking()
        {
            return View();
        }

        [HttpGet("Home/Careers")]
        [HttpGet("Careers")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult Careers()
        {
            return View();
        }

        [HttpGet("releases/android/RELEASE")]
        [ResponseCache(VaryByHeader = "User-Agent", Duration = 30, Location = ResponseCacheLocation.Any)]
        [OutputCache(Duration = int.MaxValue)]
        public IActionResult AndroidReleaseFile()
        {
            return View();
        }

        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
