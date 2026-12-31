using Flurl.Http.Testing;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

using Models;

using System.Text.Json;

namespace Messaging.Tests
{
    /// <summary>
    /// Inbound texts to numbers with no client registration ("not onboarded") and the error text stored for failed
    /// forwards. Self-contained: a temporary SQLite file per test, every HTTP call faked with Flurl's HttpTest.
    /// </summary>
    public class NotOnboardedTests : IDisposable
    {
        private const string Ours = "2065550100";
        private const string Texter = "2065550177";
        private const string CustomerSecret = "customer-secret-must-not-leak";
        private const string CallbackUrl = "https://customer.example.test/app/webtexting/inbound-hook.php?provider=accelerate-networks";

        private readonly List<string> _paths = [];

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in _paths)
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }

        private async Task<MessagingContext> NewDbAsync(bool registered = false)
        {
            string path = Path.Combine(Path.GetTempPath(), $"not-onboarded-test-{Guid.NewGuid():N}.db");
            _paths.Add(path);
            var db = new MessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options) { DbPath = path };
            await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
            if (registered)
            {
                db.ClientRegistrations.Add(new ClientRegistration { AsDialed = Ours, CallbackUrl = CallbackUrl, ClientSecret = CustomerSecret });
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
            return db;
        }

        private static AppSettings Settings() => new()
        {
            ConnectionStrings = new() { PComNetIncomingToken = "inbound-token" },
            InboundMultipart = new() { HoldSeconds = 0 },
        };

        private static HttpContext InboundForm(string message, string to = Ours)
        {
            var context = new DefaultHttpContext();
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["msisdn"] = Texter,
                ["to"] = to,
                ["message"] = message,
                ["serversecret"] = "vendor-secret",
            });
            return context;
        }

        private static MessageRecord Inbound(DateTime receivedUtc, bool succeeded = false, string rawResponse = "", MessageType type = MessageType.SMS, string to = Ours, MessageSource source = MessageSource.Incoming)
        {
            var forward = new ForwardedMessage { From = $"1{Texter}", To = $"1{to}", Content = $"text at {receivedUtc:O}", DateReceivedUTC = receivedUtc, MessageType = type };
            return new MessageRecord
            {
                From = forward.From,
                To = forward.To,
                Content = forward.Content,
                MessageType = type,
                MessageSource = source,
                DateReceivedUTC = receivedUtc,
                Succeeded = succeeded,
                RawResponse = rawResponse,
                ToForward = forward.ToRedactedJson(),
            };
        }

        // ---- arrival ------------------------------------------------------------------------------------------------

        [Fact]
        public async Task ATextToANumberWithNoRegistrationIsStoredAsNotOnboardedAndTheCarrierGets200()
        {
            using var db = await NewDbAsync();
            using var http = new HttpTest();
            double before = NotOnboarded.Texts.WithLabels("sms").Value;

            var result = await Endpoints.InboundSMSFirstPointComAsync(InboundForm("Are you open today?"), "inbound-token", Settings(), db);

            var ok = Assert.IsType<Ok<string>>(result.Result);
            Assert.Equal(NotOnboarded.CarrierAnswer, ok.Value);
            var record = await db.Messages.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(NotOnboarded.RawResponse, record.RawResponse);
            Assert.StartsWith("Not onboarded:", record.RawResponse);
            Assert.True(NotOnboarded.Is(record));
            // Unsucceeded on purpose: that is what a later registration replays.
            Assert.False(record.Succeeded);
            Assert.Equal($"1{Ours}", record.To);
            Assert.Equal("Are you open today?", record.Content);
            Assert.Equal("Are you open today?", JsonSerializer.Deserialize<ForwardedMessage>(record.ToForward)!.Content);
            Assert.True(NotOnboarded.Texts.WithLabels("sms").Value - before >= 1);
            http.ShouldNotHaveMadeACall();
        }

        [Fact]
        public void MarkCountsByTypeAndLeavesTheTextUnsucceeded()
        {
            var mms = Inbound(DateTime.UtcNow, succeeded: true, type: MessageType.MMS);
            double before = NotOnboarded.Texts.WithLabels("mms").Value;
            NotOnboarded.Mark(mms);
            Assert.False(mms.Succeeded);
            Assert.Equal(NotOnboarded.RawResponse, mms.RawResponse);
            Assert.True(NotOnboarded.Texts.WithLabels("mms").Value - before >= 1);
            Assert.False(NotOnboarded.Is(Inbound(DateTime.UtcNow, rawResponse: "Failed to forward message to 12065550100 at https://x 500")));
        }

        // ---- failure list and replay --------------------------------------------------------------------------------

        [Fact]
        public async Task TheFailedListLeavesOutNotOnboardedTexts()
        {
            using var db = await NewDbAsync();
            var now = DateTime.UtcNow;
            var failed = Inbound(now.AddMinutes(-2), rawResponse: $"Failed to forward message to 1{Ours} at {CallbackUrl} 500 oops");
            var notOnboarded = Inbound(now.AddMinutes(-1), rawResponse: NotOnboarded.RawResponse);
            var delivered = Inbound(now.AddMinutes(-3), succeeded: true, rawResponse: "ok");
            db.Messages.AddRange(failed, notOnboarded, delivered);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var result = await Endpoints.AllFailedMessagesAsync(db, now.AddDays(-1), now.AddDays(1));

            var ok = Assert.IsType<Ok<MessageRecord[]>>(result.Result);
            Assert.Equal([failed.Id], ok.Value!.Select(x => x.Id));
        }

        [Fact]
        public async Task ARegistrationReplaysNotOnboardedAndFailedTextsOfTheLastTwoWeeks()
        {
            using var db = await NewDbAsync();
            var now = DateTime.UtcNow;
            var notOnboarded = Inbound(now.AddDays(-2), rawResponse: NotOnboarded.RawResponse);
            var legacy = Inbound(now.AddDays(-3), rawResponse: $"1{Ours} is not registered as a client.");
            var failedMms = Inbound(now.AddDays(-1), rawResponse: "Failed to forward message to x", type: MessageType.MMS);
            db.Messages.AddRange(
                notOnboarded, legacy, failedMms,
                Inbound(now.AddDays(-15), rawResponse: NotOnboarded.RawResponse),             // too old
                Inbound(now.AddHours(-1), succeeded: true, rawResponse: "ok"),                // delivered
                Inbound(now.AddHours(-1), rawResponse: NotOnboarded.RawResponse, to: "2065550199"), // another number
                Inbound(now.AddHours(-1), source: MessageSource.Outgoing));                   // outgoing
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var replay = await InboundReplay.CandidatesAsync(db, Ours, now);

            // Oldest first, so the client gets them in the order they were sent.
            Assert.Equal([legacy.Id, notOnboarded.Id, failedMms.Id], replay.Select(x => x.Id));
        }

        [Fact]
        public async Task TheReplayCapKeepsTheNewestThirty()
        {
            using var db = await NewDbAsync();
            var now = DateTime.UtcNow;
            var all = Enumerable.Range(1, 40).Select(i => Inbound(now.AddHours(-i), rawResponse: NotOnboarded.RawResponse)).ToList();
            db.Messages.AddRange(all);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var replay = await InboundReplay.CandidatesAsync(db, Ours, now);

            Assert.Equal(InboundReplay.MaxTexts, replay.Count);
            Assert.Equal(all.Take(30).Select(x => x.Id).Reverse(), replay.Select(x => x.Id));
        }

        // ---- the stored error of a failed forward -------------------------------------------------------------------

        [Fact]
        public async Task AForwardToAHostThatDoesNotResolveStoresTheErrorAndTheUrl()
        {
            using var db = await NewDbAsync(registered: true);
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).SimulateException(new HttpRequestException("Name or service not known (customer.example.test:443)"));

            var result = await Endpoints.InboundSMSFirstPointComAsync(InboundForm("hello"), "inbound-token", Settings(), db);

            // Unchanged: the carrier is told the text was received.
            Assert.IsType<Ok<string>>(result.Result);
            var record = await db.Messages.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.False(record.Succeeded);
            Assert.False(NotOnboarded.Is(record));
            Assert.Equal($"Failed to forward message to 1{Ours} at {CallbackUrl} Name or service not known (customer.example.test:443)", record.RawResponse);
            Assert.DoesNotContain(CustomerSecret, record.RawResponse);
        }

        [Fact]
        public async Task AForwardThatGetsAnHttpErrorStoresTheStatusAndBody()
        {
            using var db = await NewDbAsync(registered: true);
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("failed send, please retry later", 500);

            await Endpoints.InboundSMSFirstPointComAsync(InboundForm("hello"), "inbound-token", Settings(), db);

            var record = await db.Messages.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.False(record.Succeeded);
            Assert.Equal($"Failed to forward message to 1{Ours} at {CallbackUrl} 500 failed send, please retry later", record.RawResponse);
        }

        [Fact]
        public async Task AForwardThatTimesOutSaysSo()
        {
            using var db = await NewDbAsync(registered: true);
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).SimulateTimeout();

            await Endpoints.InboundSMSFirstPointComAsync(InboundForm("hello"), "inbound-token", Settings(), db);

            var record = await db.Messages.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.False(record.Succeeded);
            Assert.Equal($"Failed to forward message to 1{Ours} at {CallbackUrl} timed out", record.RawResponse);
        }
    }
}
