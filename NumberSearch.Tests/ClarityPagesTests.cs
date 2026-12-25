using Microsoft.AspNetCore.Routing;

using NumberSearch.Mvc.Models;

using Xunit;

namespace NumberSearch.Tests
{
    public class ClarityPagesTests
    {
        private static bool May(string page, string? project = "abcdef1234", string method = "GET")
        {
            var parts = page.Split('/');
            return ClarityPages.MayRecord(project, method, new RouteValueDictionary { ["controller"] = parts[0], ["action"] = parts[1] });
        }

        [Theory]
        [InlineData("Home/Index")]
        [InlineData("home/about")]
        [InlineData("Services/Index")]
        [InlineData("Hardware/SpecificProduct")]
        [InlineData("Blog/Index")]
        public void PublicPagesMayBeRecorded(string page) => Assert.True(May(page));

        [Theory]
        [InlineData("Cart/Index")]
        [InlineData("Cart/Checkout")]
        [InlineData("Cart/ExistingOrder")]
        [InlineData("NewClient/Index")]
        [InlineData("Porting/Index")]
        [InlineData("PortNotifier/Index")]
        [InlineData("Lookup/Index")]
        [InlineData("Search/Search")]
        [InlineData("Services/Internet")]
        [InlineData("Hardware/PartnerPriceList")]
        [InlineData("Home/Error")]
        [InlineData("Home/Order")]
        [InlineData("New/Page")]
        public void OtherPagesAreNeverRecorded(string page) => Assert.False(May(page));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("abc'><script>")]
        [InlineData("abcdef1234\n")]
        public void NoValidProjectMeansOff(string? project) => Assert.False(May("Home/Index", project));

        [Fact]
        public void FormPostsAndIdsAreNotRecorded()
        {
            Assert.False(May("Home/Index", method: "POST"));
            Assert.False(ClarityPages.MayRecord("abcdef1234", "GET", new RouteValueDictionary { ["controller"] = "Home", ["action"] = "Index", ["id"] = "1" }));
        }
    }
}
