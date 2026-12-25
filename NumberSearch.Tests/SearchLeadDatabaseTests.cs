using Dapper;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Npgsql;

using NumberSearch.DataAccess.Models;
using NumberSearch.Mvc.Models;
using NumberSearch.Mvc.WorkerServices;

using System.Net;
using System.Text.RegularExpressions;

using Xunit;

namespace NumberSearch.Tests
{
    /// <summary>
    /// Leads, trust and hidden numbers against a throwaway PostgreSQL on this machine. Skipped unless LEADS_TEST_POSTGRES
    /// holds a connection string to one that has the production tables and SearchLeadDesk.sql. LEADS_TEST_POSTGRES_OLD is
    /// the same without SearchLeadDesk.sql. The tests empty the tables they use, so any other host is refused.
    /// The introduction form also needs DNS.
    /// </summary>
    public sealed partial class SearchLeadDatabaseTests : IDisposable
    {
        private const string Spare = "2065550101", UsedSpare = "2065550102", BulkVS = "2065550201", FirstPoint = "2065550301", Ringer = "2065550401";
        private readonly List<IDisposable> _disposables = [];
        private readonly string _postgres;

        public SearchLeadDatabaseTests() => _postgres = Connect("LEADS_TEST_POSTGRES");

        private static string Connect(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{name} is not set.");
            Assert.Equal("127.0.0.1", new NpgsqlConnectionStringBuilder(value).Host);

            using var connection = new NpgsqlConnection(value);
            connection.Execute("""
                TRUNCATE public."SearchLeads", public."SearchQueries", public."SearchLeadCartItems", public."PhoneNumbers", public."OwnedPhoneNumbers",
                    public."ProductOrders", public."PurchasedPhoneNumbers", public."PortedPhoneNumbers", public."EmergencyInformation", public."Orders", public."SentEmails" CASCADE;
                """);

            foreach (var (number, source, city) in new[] { (BulkVS, "BulkVS", "Hiddenville"), (FirstPoint, "FirstPointCom", "Seattle"), (Ringer, "Ringer", "Seattle") })
            {
                connection.Execute("""
                    INSERT INTO public."PhoneNumbers" VALUES (@number, 206, 555, right(@number, 4)::integer, @city, 'WA', @source, now()::timestamp, 'Standard', false)
                    """, new { number, source, city });
            }

            foreach (var number in new[] { Spare, UsedSpare })
            {
                connection.Execute("""
                    INSERT INTO public."OwnedPhoneNumbers" ("DialedNumber", "IngestedFrom", "DateIngested", "Active", "Status", "BillingClientId") VALUES (@number, 'PortControl', now()::timestamp, true, 'Unassigned', @client)
                    """, new { number, client = number == UsedSpare ? "42" : "" });
            }

            return value!;
        }

        public void Dispose()
        {
            _disposables.ForEach(x => x.Dispose());
        }

        private T Scalar<T>(string sql, object? values = null, string? postgres = null)
        {
            using var connection = new NpgsqlConnection(postgres ?? _postgres);
            return connection.ExecuteScalar<T>(sql, values)!;
        }

        /// <summary> A new browser. Never uses user secrets and never starts the loop that orders numbers. </summary>
        private HttpClient Browser(string? postgres = null, IBackgroundTaskQueue? queue = null)
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__PostgresqlProd", postgres ?? _postgres);
            Environment.SetEnvironmentVariable("ConnectionStrings__SearchToken", "staff-link");
            var app = new WebApplicationFactory<Mvc.Program>().WithWebHostBuilder(x => x.UseEnvironment("Production").ConfigureTestServices(services =>
            {
                if (queue is not null)
                {
                    services.AddSingleton(queue);
                }
            }));
            _disposables.Add(app);
            return app.CreateClient();
        }

        [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
        private static partial Regex Antiforgery();

        private static async Task<string> PostAsync(HttpClient browser, string page, string action, params (string, string)[] fields)
        {
            var form = fields.ToDictionary(x => x.Item1, x => x.Item2);
            form["__RequestVerificationToken"] = Antiforgery().Match(await browser.GetStringAsync(page)).Groups[1].Value;
            var response = await browser.PostAsync(action, new FormUrlEncodedContent(form));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return body;
        }

        private async Task<Guid> IntroduceAsync(HttpClient browser, string email = "pat.lead@gmail.com", string? postgres = null)
        {
            await PostAsync(browser, "/Search?query=206", "/Search/Introduction", ("Name", "<b>Pat</b>"), ("Email", email), ("ContactPhoneNumber", "2065550123"), ("Query", "206"), ("View", "Recommended"), ("Page", "1"));
            return Scalar<Guid>("SELECT \"SearchLeadId\" FROM public.\"SearchLeads\" ORDER BY \"DateSubmitted\" DESC LIMIT 1", postgres: postgres);
        }

        private Task<string> OpenLinkAsync(HttpClient browser, string token) => PostAsync(browser, "/Search/Private", "/Search/Private", ("privateToken", token));

        private static async Task AssertOrdinaryAsync(HttpClient browser)
        {
            foreach (var view in new[] { "Recommended", "Sequential", "Location" })
            {
                var page = await browser.GetStringAsync($"/Search?query=206&view={view}");
                Assert.Contains("2 available numbers found", page);
                Assert.Contains(FirstPoint, page);
                Assert.Contains(Ringer, page);
                Assert.DoesNotContain(BulkVS, page);
                Assert.DoesNotContain(Spare, page);
                Assert.DoesNotContain("Hiddenville", page);
            }

            foreach (var hidden in new[] { BulkVS, Spare, UsedSpare })
            {
                var exact = await browser.GetStringAsync($"/Search?query={hidden}");
                Assert.Contains($"{hidden} is not available.", exact);
                Assert.DoesNotContain("AddToCart(", exact);
            }
        }

        [Fact]
        public async Task TrustOpensAndClosesTheHiddenNumbersAtOnce()
        {
            var browser = Browser();
            var lead = await IntroduceAsync(browser);
            await AssertOrdinaryAsync(browser);

            Assert.True(await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres));
            var page = await browser.GetStringAsync("/Search?query=206");
            Assert.Contains("4 available numbers found", page);
            Assert.Contains(BulkVS, page);
            Assert.Contains(Spare, page);
            Assert.DoesNotContain(UsedSpare, page);
            Assert.Contains("Hiddenville", await browser.GetStringAsync("/Search?query=206&view=Location"));

            Assert.True(await SearchLeadDesk.RemoveTrustAsync(lead, "dan", DateTime.Now, _postgres));
            await AssertOrdinaryAsync(browser);
        }

        [Fact]
        public async Task TrustedViewWorksWithNoNumbersForSale()
        {
            var browser = Browser();
            var lead = await IntroduceAsync(browser);
            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
            Scalar<int>("DELETE FROM public.\"PhoneNumbers\"");
            Scalar<int>("""
                INSERT INTO public."OwnedPhoneNumbers" ("DialedNumber", "IngestedFrom", "DateIngested", "Active", "Status") SELECT '360555' || lpad(n::text, 4, '0'), 'PortControl', now()::timestamp, true, 'Unassigned' FROM generate_series(1, 120) n
                """);

            var last = await browser.GetStringAsync("/Search?query=360&page=3&view=Sequential");
            Assert.Contains("120 available numbers found", last);
            Assert.Contains("Page 3 of 3", last);
            Assert.Contains("3605550120", last);
            Assert.DoesNotContain("3605550100", last);
            Assert.DoesNotContain("AddToCart(", last);
        }

        [Fact]
        public async Task TypingATrustedEmailGivesNothing()
        {
            var lead = await IntroduceAsync(Browser());
            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);

            var stranger = Browser();
            Assert.NotEqual(lead, await IntroduceAsync(stranger));
            await AssertOrdinaryAsync(stranger);
        }

        [Fact]
        public async Task PrivateLinks()
        {
            var lead = await IntroduceAsync(Browser());
            Assert.Null(await SearchLeadDesk.CreateLinkAsync(lead, "dan", DateTime.Now, _postgres));
            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
            var token = (await SearchLeadDesk.CreateLinkAsync(lead, "dan", DateTime.Now, _postgres))!;
            Assert.Equal(0, Scalar<int>("SELECT count(*) FROM public.\"SearchLeads\" WHERE \"SearchLeads\"::text LIKE @token", new { token = $"%{token}%" }));

            var wrong = Browser();
            Assert.DoesNotContain("You can now see", await OpenLinkAsync(wrong, SearchLeadTrust.NewToken()));
            Assert.DoesNotContain("You can now see", await OpenLinkAsync(wrong, SearchLeadTrust.HashToken(token)));
            Assert.Contains("introductionModal", await wrong.GetStringAsync("/Search?query=206"));

            var phone = Browser();
            Assert.Contains("You can now see", await OpenLinkAsync(phone, token));
            Assert.Contains(Spare, await phone.GetStringAsync("/Search?query=206"));

            // Replacing it stops the old link and the browser that used it.
            var second = (await SearchLeadDesk.CreateLinkAsync(lead, "dan", DateTime.Now, _postgres))!;
            Assert.DoesNotContain(Spare, await phone.GetStringAsync("/Search?query=206"));
            Assert.DoesNotContain("You can now see", await OpenLinkAsync(phone, token));
            Assert.Contains("You can now see", await OpenLinkAsync(phone, second));
            Assert.Contains(Spare, await phone.GetStringAsync("/Search?query=206"));

            Assert.True(await SearchLeadDesk.RevokeLinkAsync(lead, _postgres));
            await AssertOrdinaryAsync(phone);
            Assert.DoesNotContain("You can now see", await OpenLinkAsync(phone, second));

            // Trusting the lead again doesn't revive a link it had before.
            var third = (await SearchLeadDesk.CreateLinkAsync(lead, "dan", DateTime.Now, _postgres))!;
            await SearchLeadDesk.RemoveTrustAsync(lead, "dan", DateTime.Now, _postgres);
            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
            Assert.DoesNotContain("You can now see", await OpenLinkAsync(phone, third));
        }

        [Fact]
        public async Task HiddenAndManualNumbersNeverReachTheCart()
        {
            async Task AssertRefusedAsync(HttpClient browser, string number, string type = "PhoneNumber")
            {
                var response = await browser.GetAsync($"/Cart/Add/{type}/{number}/1");
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            var browser = Browser();
            // Without introducing yourself, after it, and as a trusted lead.
            foreach (var number in new[] { BulkVS, Spare, Ringer })
            {
                await AssertRefusedAsync(browser, number);
            }
            var lead = await IntroduceAsync(browser);
            foreach (var number in new[] { BulkVS, Spare, Ringer })
            {
                await AssertRefusedAsync(browser, number);
            }
            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
            foreach (var number in new[] { Spare, Ringer })
            {
                await AssertRefusedAsync(browser, number);
            }
            foreach (var number in new[] { BulkVS, Spare })
            {
                await AssertRefusedAsync(browser, number, "PortedPhoneNumber");
            }

            // Nothing was deleted from the inventory, and nothing is on its way to a supplier.
            Assert.Equal(3, Scalar<int>("SELECT count(*) FROM public.\"PhoneNumbers\""));
            Assert.Equal(0, Scalar<int>("SELECT count(*) FROM public.\"PurchasedPhoneNumbers\""));
            Assert.Equal(0, Scalar<int>("SELECT count(*) FROM public.\"SearchLeadCartItems\""));

            // A trusted lead gets past the gate, to the check whether BulkVS still has the number. There is no BulkVS account here, so it ends there.
            Assert.False((await browser.GetAsync($"/Cart/Add/PhoneNumber/{BulkVS}/1")).IsSuccessStatusCode);
            Assert.Equal(1, Scalar<int>("SELECT count(*) FROM public.\"PurchasedPhoneNumbers\" WHERE \"DialedNumber\" = @BulkVS AND NOT \"Completed\"", new { BulkVS }));
        }

        [Fact]
        public async Task RequestsAreSavedOnceAndOrderNothing()
        {
            var browser = Browser();
            var lead = await IntroduceAsync(browser);
            Task<string> Request(HttpClient from, string number) => PostAsync(from, "/Search?query=206", "/Search/RequestNumber", ("dialedNumber", number), ("query", "206"), ("view", "Recommended"), ("page", "1"));

            Assert.Contains("We have your request", await Request(browser, Ringer));
            foreach (var number in new[] { Spare, UsedSpare, BulkVS, FirstPoint, "2065559999" })
            {
                Assert.Contains("no longer available", await Request(browser, number));
            }

            await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
            Assert.Contains("We have your request", await Request(browser, Spare));
            Assert.Contains("already requested", await Request(browser, Spare));
            Assert.Contains("no longer available", await Request(browser, UsedSpare));

            // Held for the first lead until staff close the request.
            var second = Browser();
            var secondLead = await IntroduceAsync(second, "sam.lead@gmail.com");
            await SearchLeadDesk.TrustAsync(secondLead, "dan", DateTime.Now, _postgres);
            Assert.DoesNotContain(Spare, await second.GetStringAsync("/Search?query=206"));
            Assert.Equal(NumberRequestResult.NotAvailable, await SearchLeadNumberRequest.CreateAsync(secondLead, Spare, NumberVisibility.TrustedLead, DateTime.Now, _postgres));
            Assert.True(await NumberInventory.IsPromisedAsync(Spare, _postgres));

            var person = Assert.Single(await SearchLeadDesk.GetAllAsync(_postgres), x => x.Requests.Length == 2);
            Assert.True(await SearchLeadDesk.CloseRequestAsync(person.Requests.Single(x => x.Spare).SearchLeadNumberRequestId, "dan", DateTime.Now, _postgres));
            Assert.Contains(Spare, await second.GetStringAsync("/Search?query=206"));

            Assert.Equal(0, Scalar<int>("SELECT (SELECT count(*) FROM public.\"PurchasedPhoneNumbers\") + (SELECT count(*) FROM public.\"ProductOrders\") + (SELECT count(*) FROM public.\"Orders\")"));
        }

        [Fact]
        public async Task StaffLinkSeesBulkVSButNotOurOwnNumbers()
        {
            var browser = Browser();
            var page = await browser.GetStringAsync("/Search?query=206&token=staff-link");
            Assert.Contains(BulkVS, page);
            Assert.DoesNotContain(Spare, page);
            Assert.Contains("tell us who you are", await PostAsync(browser, "/Search?query=206", "/Search/RequestNumber", ("dialedNumber", Ringer), ("query", "206")));
        }

        [Fact]
        public async Task PublicIngestPageLeavesOutBulkVS()
        {
            var page = await Browser().GetStringAsync("/Ingest");
            Assert.Contains("2 Phone Numbers in Inventory", page);
        }

        [Fact]
        public async Task ABlockedPersonIsOnlyLetInByTrust()
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__BlockedEmails", "blocked.lead@gmail.com");
            try
            {
                var browser = Browser();
                var lead = await IntroduceAsync(browser, "blocked.lead@gmail.com");
                Assert.DoesNotContain(FirstPoint, await browser.GetStringAsync("/Search?query=206"));
                await SearchLeadDesk.TrustAsync(lead, "dan", DateTime.Now, _postgres);
                Assert.Contains(Spare, await browser.GetStringAsync("/Search?query=206"));
                await SearchLeadDesk.RemoveTrustAsync(lead, "dan", DateTime.Now, _postgres);
                Assert.DoesNotContain(FirstPoint, await browser.GetStringAsync("/Search?query=206"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("ConnectionStrings__BlockedEmails", null);
            }
        }

        [Fact]
        public async Task SupportIsEmailedOncePerPersonPerDay()
        {
            async Task<SearchLead> NewLead(string email, string phone, bool blocked = false)
            {
                var lead = new SearchLead { Name = "Pat", Email = email, ContactPhoneNumber = phone, Blocked = blocked };
                Assert.True(await lead.PostAsync(_postgres));
                return lead;
            }

            var sent = new List<Email>();
            Task<bool> Works(Email email) { sent.Add(email); return Task.FromResult(true); }

            // A mail server that fails, in either way, bothers nobody and doesn't use up the day's mail.
            var lead = await NewLead("pat@example.com", "2065550100");
            Assert.False(await SearchLeadNotification.SendAsync(lead, null, _ => throw new InvalidOperationException("down"), _postgres));
            Assert.False(await SearchLeadNotification.SendAsync(lead, null, _ => Task.FromResult(false), _postgres));
            Assert.True(await SearchLeadNotification.SendAsync(lead, null, Works, _postgres));
            Assert.False(await SearchLeadNotification.SendAsync(lead, null, Works, _postgres));

            Assert.False(await SearchLeadNotification.SendAsync(await NewLead("PAT@example.com", "2065550111"), null, Works, _postgres));
            Assert.False(await SearchLeadNotification.SendAsync(await NewLead("other@example.com", "2065550100"), null, Works, _postgres));
            Assert.False(await SearchLeadNotification.SendAsync(await NewLead("bad@example.com", "2065550112", true), null, Works, _postgres));
            Assert.True(await SearchLeadNotification.SendAsync(await NewLead("sam@example.com", "2065550113"), null, Works, _postgres));

            Scalar<int>("UPDATE public.\"SearchLeads\" SET \"DateNotified\" = \"DateNotified\" - interval '25 hours'");
            Assert.True(await SearchLeadNotification.SendAsync(await NewLead("pat@example.com", "2065550100"), null, Works, _postgres));
            Assert.Equal(3, sent.Count);
        }

        /// <summary> The queued mail itself is not sent, because that would reach the real mail server. </summary>
        [Fact]
        public async Task OnlyUnblockedLeadsQueueAnEmail()
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__SmtpUsername", "nobody@example.com");
            Environment.SetEnvironmentVariable("ConnectionStrings__BlockedEmails", "blocked.lead@gmail.com");
            try
            {
                var queue = new Queue();
                _ = await IntroduceAsync(Browser(queue: queue), "blocked.lead@gmail.com");
                Assert.False(queue.Item.Task.IsCompleted);
                _ = await IntroduceAsync(Browser(queue: queue));
                Assert.True(queue.Item.Task.IsCompleted);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ConnectionStrings__SmtpUsername", null);
                Environment.SetEnvironmentVariable("ConnectionStrings__BlockedEmails", null);
            }
        }

        /// <summary> Orders and quotes from before BulkVS was hidden still open and keep their numbers. </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExistingOrdersKeepTheirBulkVSNumbers(bool quote)
        {
            var id = Guid.NewGuid();
            Scalar<int>("""
                INSERT INTO public."Orders" ("OrderId", "DateSubmitted", "Email", "FirstName", "LastName", "ContactPhoneNumber", "BackgroundWorkCompleted", "Quote") VALUES (@id, now()::timestamp, 'old.customer@gmail.com', 'Old', 'Customer', '2065550123', true, @quote);
                INSERT INTO public."ProductOrders" ("OrderId", "DialedNumber", "Quantity", "CreateDate") VALUES (@id, @BulkVS, 1, now()::timestamp);
                INSERT INTO public."PurchasedPhoneNumbers" ("OrderId", "DialedNumber", "IngestedFrom", "DateIngested", "DateOrdered", "Completed", "OrderResponse") VALUES (@id, @BulkVS, 'BulkVS', now()::timestamp, now()::timestamp, true, '');
                """, new { id, BulkVS, quote });

            var browser = Browser();
            var page = await browser.GetStringAsync($"/Cart/Order/{id}");
            Assert.Contains(BulkVS, page);

            // This puts the order in the session, and then the form is sent again.
            _ = await browser.GetStringAsync($"/Cart/Order/{id}?AddPortingInfo=true");
            var result = await PostAsync(browser, "/Search?query=206", "/Cart/Submit", ("Cart.Order.OrderId", id.ToString()), ("Cart.Order.Email", "old.customer@gmail.com"),
                ("Cart.Order.FirstName", "Old"), ("Cart.Order.LastName", "Customer"), ("Cart.Order.ContactPhoneNumber", "2065550123"), ("Cart.Order.VoiceProductAcknowledged", "true"));
            Assert.DoesNotContain("was removed from your cart", result);
            Assert.Equal(1, Scalar<int>("SELECT count(*) FROM public.\"ProductOrders\" WHERE \"OrderId\" = @id AND \"DialedNumber\" = @BulkVS", new { id, BulkVS }));
            Assert.Equal(1, Scalar<int>("SELECT count(*) FROM public.\"PurchasedPhoneNumbers\" WHERE \"OrderId\" = @id AND \"DialedNumber\" = @BulkVS", new { id, BulkVS }));
        }

        private sealed class Queue : IBackgroundTaskQueue
        {
            public TaskCompletionSource<Func<CancellationToken, Task>> Item { get; } = new();
            public void QueueBackgroundWorkItem(Func<CancellationToken, Task> workItem) => Item.TrySetResult(workItem);
            public Task<Func<CancellationToken, Task>> DequeueAsync(CancellationToken cancellationToken) => Item.Task;
        }

        private sealed class Lifetime(CancellationToken stopping) : IHostApplicationLifetime
        {
            public CancellationToken ApplicationStarted => default;
            public CancellationToken ApplicationStopping => stopping;
            public CancellationToken ApplicationStopped => default;
            public void StopApplication() { }
        }

        /// <summary> The worker that orders numbers after checkout, with an order that should never have been possible. </summary>
        [Fact]
        public async Task TheOrderWorkerNeverBuysOurOwnOrManualNumbers()
        {
            var order = Guid.NewGuid();
            Scalar<int>("UPDATE public.\"PhoneNumbers\" SET \"DialedNumber\" = @Spare WHERE \"DialedNumber\" = @BulkVS", new { Spare, BulkVS });
            Scalar<int>("INSERT INTO public.\"Orders\" (\"OrderId\", \"DateSubmitted\", \"BackgroundWorkCompleted\") VALUES (@order, now()::timestamp, false)", new { order });
            foreach (var number in new[] { Spare, Ringer })
            {
                Scalar<int>("INSERT INTO public.\"PurchasedPhoneNumbers\" (\"OrderId\", \"DialedNumber\", \"IngestedFrom\", \"DateIngested\", \"DateOrdered\", \"Completed\", \"OrderResponse\") VALUES (@order, @number, 'BulkVS', now()::timestamp, now()::timestamp, false, '')", new { order, number });
            }

            using var stop = new CancellationTokenSource();
            var queue = new Queue();
            var loop = new MonitorLoop(queue, new Lifetime(stop.Token), new MvcConfiguration { PostgresqlProd = _postgres }).MonitorAsync();
            var work = await queue.Item.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await work(CancellationToken.None);

            // An attempt would have left the supplier's answer here.
            Assert.Equal(2, Scalar<int>("SELECT count(*) FROM public.\"PurchasedPhoneNumbers\" WHERE NOT \"Completed\" AND \"OrderResponse\" = ''"));
            Assert.Equal(0, Scalar<int>("SELECT count(*) FROM public.\"PhoneNumbers\" WHERE \"Purchased\""));
        }

        /// <summary> The website before SearchLeadDesk.sql has run: ordinary search works and nobody is trusted. </summary>
        [Fact]
        public async Task PublicSearchWorksWithoutTheNewColumns()
        {
            var old = Connect("LEADS_TEST_POSTGRES_OLD");
            var browser = Browser(old);
            await IntroduceAsync(browser, postgres: old);
            Assert.False(await SearchLeadNotification.SendAsync(new SearchLead { Name = "Pat", Email = "pat@example.com", ContactPhoneNumber = "2065550100" }, null, _ => Task.FromResult(true), old));
            await AssertOrdinaryAsync(browser);
            Assert.Contains("could not save your request", await PostAsync(browser, "/Search?query=206", "/Search/RequestNumber", ("dialedNumber", Ringer), ("query", "206")));
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.GetAsync($"/Cart/Add/PhoneNumber/{BulkVS}/1")).StatusCode);
        }
    }
}
