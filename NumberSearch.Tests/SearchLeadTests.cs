using Microsoft.AspNetCore.Mvc;

using NumberSearch.DataAccess;
using NumberSearch.DataAccess.Models;
using NumberSearch.Mvc.Controllers;
using NumberSearch.Mvc.Models;

using System.Reflection;

using Xunit;

namespace NumberSearch.Tests
{
    /// <summary>
    /// The rules behind leads, trust and hidden numbers. No database needed, see SearchLeadDatabaseTests for the rest.
    /// </summary>
    public class SearchLeadTests
    {
        private static readonly DateTime Day = new(2026, 12, 1, 9, 0, 0);

        private static SearchLeadDetail Lead(string email, string phone, int day = 0) =>
            new() { Name = "Pat", Email = email, ContactPhoneNumber = phone, DateSubmitted = Day.AddDays(day) };

        [Fact]
        public void OnlyTheExactLeadIsTrusted()
        {
            var trusted = new SearchLeadTrust { SearchLeadId = Guid.NewGuid(), Trusted = true };

            Assert.True(SearchLeadTrust.Allows(trusted, trusted.SearchLeadId, null));
            // Someone else who types the same email address gets a new lead with its own id.
            Assert.False(SearchLeadTrust.Allows(trusted, Guid.NewGuid(), null));
            Assert.False(SearchLeadTrust.Allows(null, trusted.SearchLeadId, null));
            Assert.False(SearchLeadTrust.Allows(new SearchLeadTrust { SearchLeadId = Guid.Empty, Trusted = true }, Guid.Empty, null));

            trusted.Trusted = false;
            Assert.False(SearchLeadTrust.Allows(trusted, trusted.SearchLeadId, null));
        }

        [Fact]
        public void ReplacingOrRevokingALinkCutsOffWhoeverOpenedIt()
        {
            var first = SearchLeadTrust.HashToken(SearchLeadTrust.NewToken());
            var trust = new SearchLeadTrust { SearchLeadId = Guid.NewGuid(), Trusted = true, LinkTokenHash = first };

            Assert.True(SearchLeadTrust.Allows(trust, trust.SearchLeadId, first));
            trust.LinkTokenHash = SearchLeadTrust.HashToken(SearchLeadTrust.NewToken());
            Assert.False(SearchLeadTrust.Allows(trust, trust.SearchLeadId, first));
            trust.LinkTokenHash = string.Empty;
            Assert.False(SearchLeadTrust.Allows(trust, trust.SearchLeadId, first));
            // The browser that filled in the form never needed the link.
            Assert.True(SearchLeadTrust.Allows(trust, trust.SearchLeadId, null));
        }

        [Fact]
        public void TokensAreLongRandomAndStoredAsAHash()
        {
            var token = SearchLeadTrust.NewToken();

            Assert.Equal(64, token.Length);
            Assert.True(SearchLeadTrust.LooksLikeToken(token));
            Assert.NotEqual(token, SearchLeadTrust.NewToken());
            Assert.NotEqual(token, SearchLeadTrust.HashToken(token));
            Assert.False(SearchLeadTrust.LooksLikeToken(null));
            Assert.False(SearchLeadTrust.LooksLikeToken(""));
            Assert.False(SearchLeadTrust.LooksLikeToken(new string('g', 64)));
        }

        [Theory]
        [InlineData("BulkVS", false, true, true)]
        [InlineData(" bulkvs ", false, true, true)]
        [InlineData("Spare", false, false, true)]
        [InlineData("FirstPointCom", true, true, true)]
        [InlineData("Ringer", true, true, true)]
        [InlineData("OwnedNumber", true, true, true)]
        public void WhoSeesWhat(string source, bool everyone, bool staffLink, bool trusted)
        {
            Assert.Equal(everyone, NumberVisibility.Everyone.CanSee(source));
            Assert.Equal(staffLink, NumberVisibility.StaffLink.CanSee(source));
            Assert.Equal(trusted, NumberVisibility.TrustedLead.CanSee(source));
        }

        [Theory]
        [InlineData("BulkVS", true, true)]
        [InlineData("FirstPointCom", true, true)]
        [InlineData("OwnedNumber", false, true)]
        [InlineData("Ringer", false, false)]
        [InlineData("CarrierX", false, false)]
        [InlineData("Ahoi", false, false)]
        [InlineData("PortControl", false, false)]
        [InlineData(NumberInventory.SpareSource, false, false)]
        [InlineData("", false, false)]
        [InlineData(null, false, false)]
        public void OnlyTwoCarriersAreOrderedAutomatically(string source, bool ordered, bool checkOut)
        {
            Assert.Equal(ordered, NumberInventory.IsOrderedAutomatically(source));
            Assert.Equal(checkOut, NumberInventory.CanCheckOut(source));
        }

        [Fact]
        public void CheckoutDropsNumbersTheVisitorMayNotHave()
        {
            Cart Filled()
            {
                var cart = new Cart();
                foreach (var (number, source) in new[] { ("2065550001", "BulkVS"), ("2065550002", "FirstPointCom"), ("2065550003", "Ringer"), ("2065550004", NumberInventory.SpareSource) })
                {
                    var phoneNumber = new PhoneNumber { DialedNumber = number, IngestedFrom = source };
                    var productOrder = new ProductOrder { DialedNumber = number, Quantity = 1 };
                    Assert.True(cart.AddPhoneNumber(ref phoneNumber, ref productOrder));
                }
                return cart;
            }

            var cart = Filled();
            Assert.Equal(["2065550001", "2065550003", "2065550004"], cart.RemoveUnavailableNumbers(NumberVisibility.Everyone).Order());
            Assert.Equal(["2065550002"], cart.PhoneNumbers.Select(x => x.DialedNumber));
            Assert.Equal(["2065550002"], cart.ProductOrders.Select(x => x.DialedNumber));

            cart = Filled();
            Assert.Equal(["2065550003", "2065550004"], cart.RemoveUnavailableNumbers(NumberVisibility.TrustedLead).Order());
        }

        [Fact]
        public void EmailEncodesWhatVisitorsType()
        {
            var lead = new SearchLead { Name = "<script>alert(1)</script>\r\nBcc: x@example.com", Email = "a\"><b>@example.com", ContactPhoneNumber = "2065550100", Query = "<img src=x>" };
            var email = SearchLeadNotification.Build(lead, "");

            Assert.Equal("support@acceleratenetworks.com", email.PrimaryEmailAddress);
            Assert.DoesNotContain("<script", email.MessageBody);
            Assert.DoesNotContain("<img", email.MessageBody);
            Assert.DoesNotContain("<b>", email.MessageBody);
            Assert.Contains("&lt;script&gt;", email.MessageBody);
            Assert.DoesNotContain('\n', email.Subject);
            Assert.DoesNotContain('\r', email.Subject);
            Assert.Contains($"https://ops.acceleratenetworks.com/Leads?lead={lead.SearchLeadId}", email.MessageBody);
        }

        [Fact]
        public void SubmissionsByTheSamePersonAreGrouped()
        {
            var first = Lead("Pat@Example.com ", "2065550100");
            var samePhone = Lead("pat@home.example", "2065550100", 1);
            var sameEmail = Lead("pat@HOME.example", "2065550101", 2);
            var other = Lead("sam@example.com", "2065550199", 3);

            var people = SearchLeadDesk.Group([first, samePhone, sameEmail, other],
                [new() { SearchLeadId = first.SearchLeadId, Query = "206", Times = 2 }, new() { SearchLeadId = sameEmail.SearchLeadId, Query = "206", Times = 1 }], [], [],
                [new() { Email = "PAT@example.com", DateSubmitted = Day }, new() { ContactPhoneNumber = "(206) 555-0199", Quote = true, DateSubmitted = Day }]);

            Assert.Equal(2, people.Length);
            Assert.Equal(other.SearchLeadId, people[0].Latest.SearchLeadId);
            Assert.False(people[0].HasOrdered);
            Assert.True(people[0].NeedsWork);
            Assert.Equal([sameEmail.SearchLeadId, samePhone.SearchLeadId, first.SearchLeadId], people[1].Leads.Select(x => x.SearchLeadId));
            Assert.Equal(3, Assert.Single(people[1].Searches).Times);
            Assert.True(people[1].HasOrdered);
            Assert.False(people[1].NeedsWork);
        }

        [Fact]
        public void BlankContactDetailsDoNotGroupStrangers()
            => Assert.Equal(2, SearchLeadDesk.Group([Lead("", ""), Lead("", "", 1)], [], [], [], [new() { Email = "", ContactPhoneNumber = null }]).Length);

        [Fact]
        public void SomeoneWhoComesBackIsNewAgain()
        {
            var old = Lead("pat@example.com", "2065550100");
            old.Status = SearchLeadDesk.Lost;
            old.StaffNotes = "Too expensive";
            old.DateStatusUpdated = Day.AddDays(1);

            SearchLeadPerson Person(params SearchLeadDetail[] leads) => Assert.Single(SearchLeadDesk.Group(leads, [], [], [], []));

            Assert.False(Person(old).NeedsWork);
            var back = Person(old, Lead("pat@example.com", "2065550100", 2));
            Assert.Equal(SearchLeadDesk.New, back.Status);
            Assert.Equal("Too expensive", back.Notes);

            old.Status = SearchLeadDesk.Spam;
            Assert.False(Person(old, Lead("pat@example.com", "2065550100", 2)).NeedsWork);
            old.Status = SearchLeadDesk.Quoted;
            Assert.Equal(SearchLeadDesk.Quoted, Person(old, Lead("pat@example.com", "2065550100", 2)).Status);
        }

        [Fact]
        public void EverySearchFormChecksTheAntiforgeryToken()
        {
            var posts = typeof(SearchController).GetMethods().Where(x => x.GetCustomAttribute<HttpPostAttribute>() is not null).ToArray();
            Assert.Equal(3, posts.Length);
            Assert.All(posts, x => Assert.NotNull(x.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()));
        }
    }
}
