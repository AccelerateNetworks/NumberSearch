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
    /// Merging of inbound "(n/m)" texts (Models.InboundMultipart, Messaging.InboundMultipartWorker). Self-contained: a
    /// temporary SQLite file per test, the customer callback faked with Flurl's HttpTest, a manual clock.
    /// </summary>
    public class InboundMultipartTests : IDisposable
    {
        private const string Ours = "2065550100";
        private const string Texter = "2065550177";
        private const string CustomerSecret = "customer-secret-must-not-leak";
        private const string CallbackUrl = "https://customer.example.test/callback";

        private readonly List<string> _paths = [];
        private readonly ManualClock _clock = new(new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc));

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in _paths)
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }

        private sealed class ManualClock(DateTime start) : TimeProvider
        {
            public DateTime Now { get; set; } = start;
            public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
            public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
        }

        private string NewDbPath()
        {
            string path = Path.Combine(Path.GetTempPath(), $"multipart-test-{Guid.NewGuid():N}.db");
            _paths.Add(path);
            return path;
        }

        private static MessagingContext Open(string path) =>
            new(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options) { DbPath = path };

        // Migrate (not EnsureCreated) so a missing or broken migration fails here as it would at startup.
        private async Task<string> NewDbAsync(bool email = false)
        {
            string path = NewDbPath();
            using var db = Open(path);
            await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
            db.ClientRegistrations.Add(new ClientRegistration
            {
                AsDialed = Ours,
                CallbackUrl = CallbackUrl,
                ClientSecret = CustomerSecret,
                Email = email ? "customer@example.com" : string.Empty,
                EmailVerified = email,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            return path;
        }

        private static AppSettings Settings(int holdSeconds = 15, int maxHoldSeconds = 60) => new()
        {
            ConnectionStrings = new() { PComNetIncomingToken = "inbound-token" },
            InboundMultipart = new() { HoldSeconds = holdSeconds, MaxHoldSeconds = maxHoldSeconds, MaxForwardAttempts = 3 },
        };

        private static HttpContext InboundForm(string message, string from = Texter)
        {
            var context = new DefaultHttpContext();
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["msisdn"] = from,
                ["to"] = Ours,
                ["message"] = message,
                ["serversecret"] = "vendor-secret",
            });
            return context;
        }

        /// <summary>Post a text to the inbound endpoint as FirstPoint would, at the manual clock's time.</summary>
        private async Task PostAsync(string path, AppSettings settings, string message, string from = Texter, bool fixTimes = true)
        {
            using var db = Open(path);
            var result = await Endpoints.InboundSMSFirstPointComAsync(InboundForm(message, from), "inbound-token", settings, db);
            Assert.IsType<Ok<string>>(result.Result);
            if (!fixTimes) { return; }
            // The endpoint stamps holds with the wall clock; move them onto the test clock.
            var now = _clock.Now;
            await db.InboundPartHolds.Where(x => x.ReceivedUtc > now).ExecuteUpdateAsync(s => s.SetProperty(x => x.ReceivedUtc, now), TestContext.Current.CancellationToken);
            await db.InboundPartGroups.Where(x => x.Status == InboundPartGroupStatus.Open && x.FirstPartUtc > now)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.FirstPartUtc, now), TestContext.Current.CancellationToken);
            await db.InboundPartGroups.Where(x => x.Status == InboundPartGroupStatus.Open && x.LastPartUtc > now)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastPartUtc, now), TestContext.Current.CancellationToken);
        }

        /// <summary>Hold a part directly with the test clock (what the endpoint does for a registered number).</summary>
        private async Task<InboundHoldOutcome> HoldAsync(string path, AppSettings settings, string content, string from = Texter)
        {
            using var db = Open(path);
            var part = new ForwardedMessage { From = $"1{from}", To = $"1{Ours}", Content = content, ClientSecret = CustomerSecret, DateReceivedUTC = _clock.Now };
            var record = new MessageRecord { From = part.From, To = part.To, Content = content, ToForward = part.ToRedactedJson(), DateReceivedUTC = _clock.Now };
            return await InboundMultipart.HoldAsync(db, part, record, settings.InboundMultipart, _clock.Now);
        }

        private InboundMultipartWorker Worker(string path, AppSettings settings) => new(settings, () => Open(path), clock: _clock);

        private static List<JsonElement> Forwarded(HttpTest http) =>
            [.. http.CallLog.Where(c => c.Request.Url.ToString() == CallbackUrl).Select(c => JsonDocument.Parse(c.RequestBody!).RootElement.Clone())];

        private static async Task<List<MessageRecord>> RecordsAsync(string path)
        {
            using var db = Open(path);
            return await db.Messages.AsNoTracking().OrderBy(x => x.DateReceivedUTC).ToListAsync(TestContext.Current.CancellationToken);
        }

        // ---- the join rule ------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("(1/2)x", true, 1, 2)]
        [InlineData("(2/2) x", true, 2, 2)]
        [InlineData("(10/10)x", true, 10, 10)]
        [InlineData("(3/7)", true, 3, 7)]
        [InlineData("(1/1)x", false, 0, 0)]
        [InlineData("(3/2)x", false, 0, 0)]
        [InlineData("(0/2)x", false, 0, 0)]
        [InlineData("(1/11)x", false, 0, 0)]
        [InlineData("(1/100)x", false, 0, 0)]
        [InlineData(" (1/2)x", false, 0, 0)]
        [InlineData("x (1/2)", false, 0, 0)]
        [InlineData("[1/2]x", false, 0, 0)]
        [InlineData("1/2 x", false, 0, 0)]
        [InlineData("Add (1/2) cup of sugar", false, 0, 0)]
        [InlineData("", false, 0, 0)]
        public void OnlyAClearPrefixCounts(string content, bool expected, int part, int total)
        {
            Assert.Equal(expected, InboundMultipart.TryParsePrefix(content, out int n, out int m, out _));
            if (expected)
            {
                Assert.Equal((part, total), (n, m));
            }
        }

        [Fact]
        public void CarrierStylePartsJoinWithNoSeparator()
        {
            // The carrier cuts at a character position: the space travels with the part, or a word is split in two.
            Assert.Equal("Hello, about the two bikes, I can bring both on Friday.",
                InboundMultipart.Merge([(1, "(1/2)Hello, about the two bikes, I "), (2, "(2/2)can bring both on Friday.")], 2));
            Assert.Equal("We will be there tomorrow morning.",
                InboundMultipart.Merge([(1, "(1/2)We will be there tomor"), (2, "(2/2)row morning.")], 2));
        }

        [Fact]
        public void OurOwnSplitterRoundTrips()
        {
            string text = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"word{i}"));
            var parts = Messaging.NonMmsFallback.SplitIntoSmsParts(text);
            Assert.InRange(parts.Length, 2, 10);
            Assert.All(parts, p => Assert.Matches(@"^\(\d+/\d+\) ", p));
            Assert.Equal(text, InboundMultipart.Merge(parts.Select((p, i) => (i + 1, p)), parts.Length));
        }

        [Fact]
        public void OurStyleAfterTrailingWhitespaceAddsNoSecondSpace()
        {
            Assert.Equal("one two", InboundMultipart.Merge([(1, "(1/2) one "), (2, "(2/2) two")], 2));
        }

        [Fact]
        public void IncompleteGroupsKeepEveryPartAsReceived()
        {
            Assert.Equal("(1/3)Hello, I (3/3)see you then.", InboundMultipart.Merge([(3, "(3/3)see you then."), (1, "(1/3)Hello, I ")], 3));
            Assert.Equal("(1/3)abc (2/3)def", InboundMultipart.Merge([(2, "(2/3)def"), (1, "(1/3)abc")], 3));
            Assert.Equal("(2/2)alone", InboundMultipart.Merge([(2, "(2/2)alone")], 2));
        }

        // ---- grouping and release -----------------------------------------------------------------------------------

        [Fact]
        public async Task InOrderPartsAreForwardedOnceAsOneText()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, settings, "(1/2)Hello, about the two bikes, I ");
            _clock.Advance(6.5);
            await PostAsync(path, settings, "(2/2)can bring both on Friday.");
            // Nothing reached the customer from the endpoint itself.
            Assert.Empty(Forwarded(http));

            Assert.Equal(1, await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken));

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("Hello, about the two bikes, I can bring both on Friday.", sent.GetProperty("Content").GetString());
            Assert.Equal(CustomerSecret, sent.GetProperty("ClientSecret").GetString());
            Assert.Equal($"1{Texter}", sent.GetProperty("From").GetString());
            Assert.Equal($"1{Ours}", sent.GetProperty("To").GetString());

            // One raw record per carrier post; the first carries the merged text under the first part's forward Id.
            var records = await RecordsAsync(path);
            Assert.Equal(2, records.Count);
            Assert.All(records, r => Assert.True(r.Succeeded));
            Assert.Equal("(1/2)Hello, about the two bikes, I ", records[0].Content);
            Assert.Equal("(2/2)can bring both on Friday.", records[1].Content);
            var stored = JsonSerializer.Deserialize<ForwardedMessage>(records[0].ToForward)!;
            Assert.Equal(sent.GetProperty("Id").GetGuid(), stored.Id);
            Assert.Equal("Hello, about the two bikes, I can bring both on Friday.", stored.Content);
            Assert.DoesNotContain(CustomerSecret, records[0].ToForward);
            Assert.StartsWith($"Merged into message {records[0].Id}", records[1].RawResponse);

            // A second pass sends nothing more.
            Assert.Equal(0, await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken));
            Assert.Single(Forwarded(http));
        }

        [Fact]
        public async Task OutOfOrderPartsAreSortedAndUseTheLowestPartsId()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await HoldAsync(path, settings, "(3/3)three");
            await HoldAsync(path, settings, "(1/3)one ");
            await HoldAsync(path, settings, "(2/3)two ");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("one two three", sent.GetProperty("Content").GetString());
            using var db = Open(path);
            var first = await db.InboundPartHolds.SingleAsync(x => x.Part == 1, TestContext.Current.CancellationToken);
            Assert.Equal(first.ForwardedMessageId, sent.GetProperty("Id").GetGuid());
            var group = await db.InboundPartGroups.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal("complete", group.ReleaseReason);
            Assert.True(group.Forwarded);
        }

        [Fact]
        public async Task AnIdenticalRepeatOfAPartIsDropped()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            Assert.Equal(InboundHoldOutcome.Held, await HoldAsync(path, settings, "(1/2)abc "));
            _clock.Advance(1);
            Assert.Equal(InboundHoldOutcome.Duplicate, await HoldAsync(path, settings, "(1/2)abc "));
            Assert.Equal(InboundHoldOutcome.Held, await HoldAsync(path, settings, "(2/2)def"));
            // The carrier repeats part 2 after the group is complete: still a repeat.
            Assert.Equal(InboundHoldOutcome.Duplicate, await HoldAsync(path, settings, "(2/2)def"));
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);
            _clock.Advance(30);
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("abc def", sent.GetProperty("Content").GetString());
            var records = await RecordsAsync(path);
            Assert.Equal(4, records.Count);
            Assert.Equal(2, records.Count(r => r.RawResponse.StartsWith("Identical repeat", StringComparison.Ordinal)));
            Assert.All(records, r => Assert.True(r.Succeeded));
        }

        [Fact]
        public async Task AMissingPartIsReleasedAfterTheIdleTimeWithItsMarkers()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await HoldAsync(path, settings, "(1/3)Hello, I ");
            _clock.Advance(6);
            await HoldAsync(path, settings, "(3/3)see you then.");
            _clock.Advance(14);
            Assert.Equal(0, await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken));
            Assert.Empty(Forwarded(http));

            _clock.Advance(1);
            Assert.Equal(1, await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken));
            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/3)Hello, I (3/3)see you then.", sent.GetProperty("Content").GetString());
            using var db = Open(path);
            Assert.Equal("timeout", (await db.InboundPartGroups.SingleAsync(TestContext.Current.CancellationToken)).ReleaseReason);
        }

        [Fact]
        public async Task ALonePartIsForwardedUnchangedWithItsOwnId()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, settings, "(1/2)Add a cup of sugar");
            _clock.Advance(15);
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/2)Add a cup of sugar", sent.GetProperty("Content").GetString());
            var record = Assert.Single(await RecordsAsync(path));
            Assert.Equal(JsonSerializer.Deserialize<ForwardedMessage>(record.ToForward)!.Id, sent.GetProperty("Id").GetGuid());
            Assert.True(record.Succeeded);
            Assert.Equal("ok", record.RawResponse);
        }

        [Fact]
        public async Task PartsThatKeepComingAreReleasedAtTheCap()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");
            var worker = Worker(path, settings);

            // Ten parts announced, one every 10 s: never 15 s idle, so only the 60 s cap releases them.
            for (int n = 1; n <= 7; n++)
            {
                await HoldAsync(path, settings, $"({n}/10)p{n}");
                await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);
                if (n < 7) { _clock.Advance(10); }
            }
            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/10)p1 (2/10)p2 (3/10)p3 (4/10)p4 (5/10)p5 (6/10)p6 (7/10)p7", sent.GetProperty("Content").GetString());
        }

        [Fact]
        public async Task ADifferentPartOneReleasesTheOpenGroupAndStartsANewOne()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await HoldAsync(path, settings, "(1/2)first message ");
            _clock.Advance(3);
            await HoldAsync(path, settings, "(1/2)second message ");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            // The old group goes out as it is, at once; the new one waits for its part 2.
            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/2)first message ", sent.GetProperty("Content").GetString());

            _clock.Advance(4);
            await HoldAsync(path, settings, "(2/2)ends here");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);
            var all = Forwarded(http);
            Assert.Equal(2, all.Count);
            Assert.Equal("second message ends here", all[1].GetProperty("Content").GetString());

            using var db = Open(path);
            var reasons = await db.InboundPartGroups.OrderBy(x => x.FirstPartUtc).Select(x => x.ReleaseReason).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["superseded", "complete"], reasons);
        }

        [Fact]
        public async Task GroupsAreKeptApartBySenderAndPartCount()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await HoldAsync(path, settings, "(1/2)a");
            await HoldAsync(path, settings, "(1/2)b", from: "2065550188");
            await HoldAsync(path, settings, "(1/3)c");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);
            Assert.Empty(Forwarded(http));
            using var db = Open(path);
            Assert.Equal(3, await db.InboundPartGroups.CountAsync(x => x.Status == InboundPartGroupStatus.Open, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task OtherTextsPassThroughAtOnce()
        {
            string path = await NewDbAsync();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, Settings(), "Add (1/2) cup of sugar");
            await PostAsync(path, Settings(), "(1/1)only one");
            await PostAsync(path, Settings(), "(1/11)too many");
            // Switched off: even a clear part goes straight through.
            await PostAsync(path, Settings(holdSeconds: 0), "(1/2)held when on");

            Assert.Equal(["Add (1/2) cup of sugar", "(1/1)only one", "(1/11)too many", "(1/2)held when on"],
                Forwarded(http).Select(x => x.GetProperty("Content").GetString()));
            using var db = Open(path);
            Assert.Equal(0, await db.InboundPartHolds.CountAsync(TestContext.Current.CancellationToken));
            Assert.All(await RecordsAsync(path), r => Assert.Equal("ok", r.RawResponse));
        }

        [Fact]
        public async Task APartIsForwardedOnItsOwnWhenItCannotBeHeld()
        {
            string path = await NewDbAsync();
            using (var db = Open(path))
            {
                await db.Database.ExecuteSqlRawAsync("DROP TABLE InboundPartHolds", TestContext.Current.CancellationToken);
            }
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, Settings(), "(1/2)still delivered", fixTimes: false);

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/2)still delivered", sent.GetProperty("Content").GetString());
            var record = Assert.Single(await RecordsAsync(path));
            Assert.True(record.Succeeded);
            Assert.Equal("ok", record.RawResponse);
        }

        [Fact]
        public async Task PendingPartsAreReleasedAtStartup()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await HoldAsync(path, settings, "(1/3)before ");
            await HoldAsync(path, settings, "(2/3)the restart");
            _clock.Advance(1);

            // A new process: its first pass releases what the old one held, even with holding now off.
            var restarted = Worker(path, settings);
            _clock.Advance(0.2);
            await HoldAsync(path, settings, "(1/2)arrived after the start ");
            Assert.Equal(1, await restarted.RunOnceAsync(true, TestContext.Current.CancellationToken));

            var sent = Assert.Single(Forwarded(http));
            Assert.Equal("(1/3)before (2/3)the restart", sent.GetProperty("Content").GetString());
            using var db = Open(path);
            var groups = await db.InboundPartGroups.OrderBy(x => x.FirstPartUtc).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal("startup", groups[0].ReleaseReason);
            // The group opened after the start waits for its own part 2, as usual.
            Assert.Equal(InboundPartGroupStatus.Open, groups[1].Status);

            // Switched off, nothing waits: what is still held goes out on the next pass.
            Assert.Equal(1, await Worker(path, Settings(holdSeconds: 0)).RunOnceAsync(false, TestContext.Current.CancellationToken));
            Assert.Equal("(1/2)arrived after the start ", Forwarded(http)[1].GetProperty("Content").GetString());
        }

        // ---- every consumer gets the merged text ----------------------------------------------------------------------

        [Fact]
        public async Task TheEmailDigestGetsTheMergedTextOnce()
        {
            string path = await NewDbAsync(email: true);
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, settings, "(1/2)abc ");
            await PostAsync(path, settings, "(2/2)def");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            using var db = Open(path);
            var item = await db.EmailDigestItems.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal("abc def", item.Content);
            var records = await RecordsAsync(path);
            Assert.Equal(records[0].Id, item.MessageRecordId);
        }

        [Fact]
        public async Task TheCallTrackingTapGetsTheMergedTextOnce()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            settings.ConnectionStrings.CallTrackingTapURL = "https://ct.example.test/v1/ingest/texts";
            settings.ConnectionStrings.CallTrackingTapSecret = "ct-shared-test-secret";
            using (var db = Open(path))
            {
                db.CallTrackingTaps.Add(new CallTrackingTapNumber { AsDialed = Ours, Enabled = true });
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            await PostAsync(path, settings, "(1/2)abc ");
            await PostAsync(path, settings, "(2/2)def");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            var sent = Assert.Single(Forwarded(http));
            using var check = Open(path);
            var item = await check.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(sent.GetProperty("Id").GetGuid(), item.MessageId);
            Assert.Equal("abc def", JsonDocument.Parse(item.Payload).RootElement.GetProperty("Content").GetString());
            Assert.DoesNotContain(CustomerSecret, item.Payload);
        }

        [Fact]
        public async Task AFailedForwardIsRetriedWithTheSameIdThenLeftForReplay()
        {
            string path = await NewDbAsync(email: true);
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("failed send, please retry later", 500);

            await HoldAsync(path, settings, "(1/2)abc ");
            _clock.Advance(1);
            await HoldAsync(path, settings, "(2/2)def");
            var worker = Worker(path, settings);
            await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);
            _clock.Advance(10);
            await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);
            Assert.Single(Forwarded(http));
            _clock.Advance(30);
            await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);
            _clock.Advance(60);
            await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);
            _clock.Advance(600);
            await worker.RunOnceAsync(false, TestContext.Current.CancellationToken);

            // MaxForwardAttempts = 3, all with one Id, so the customer's dedupe sees one text.
            var sent = Forwarded(http);
            Assert.Equal(3, sent.Count);
            Assert.Single(sent.Select(x => x.GetProperty("Id").GetGuid()).Distinct());

            using var db = Open(path);
            var group = await db.InboundPartGroups.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(InboundPartGroupStatus.Released, group.Status);
            Assert.False(group.Forwarded);
            Assert.Equal(1, await db.EmailDigestItems.CountAsync(TestContext.Current.CancellationToken));

            // Only the first record is unsucceeded, holding the merged text, so a re-registration replays one text.
            var records = await RecordsAsync(path);
            Assert.False(records[0].Succeeded);
            Assert.True(records[1].Succeeded);
            var replay = JsonSerializer.Deserialize<ForwardedMessage>(records[0].ToForward)!;
            Assert.Equal("abc def", replay.Content);
            Assert.Equal(sent[0].GetProperty("Id").GetGuid(), replay.Id);
        }

        [Fact]
        public async Task AMergedTextForANumberUnregisteredWhileHeldIsStoredAsNotOnboarded()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();

            await PostAsync(path, settings, "(1/2)abc ");
            _clock.Advance(1);
            await PostAsync(path, settings, "(2/2)def");
            using (var db = Open(path))
            {
                await db.ClientRegistrations.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
            }
            Assert.Equal(1, await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken));

            Assert.Empty(Forwarded(http));
            var records = await RecordsAsync(path);
            // The first record holds the merged text, unsucceeded and labelled not onboarded, so a registration replays it.
            Assert.False(records[0].Succeeded);
            Assert.Equal(NotOnboarded.RawResponse, records[0].RawResponse);
            Assert.Equal("abc def", JsonSerializer.Deserialize<ForwardedMessage>(records[0].ToForward)!.Content);
            Assert.True(records[1].Succeeded);
            using var check = Open(path);
            Assert.Equal(InboundPartGroupStatus.Released, (await check.InboundPartGroups.SingleAsync(TestContext.Current.CancellationToken)).Status);
        }

        [Fact]
        public async Task AMergedForwardToAHostThatDoesNotResolveStoresTheError()
        {
            string path = await NewDbAsync();
            var settings = Settings();
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).SimulateException(new HttpRequestException("Name or service not known (customer.example.test:443)"));

            await HoldAsync(path, settings, "(1/2)abc ");
            _clock.Advance(1);
            await HoldAsync(path, settings, "(2/2)def");
            await Worker(path, settings).RunOnceAsync(false, TestContext.Current.CancellationToken);

            var records = await RecordsAsync(path);
            Assert.False(records[0].Succeeded);
            Assert.Equal($"Failed to forward message to 1{Ours} at {CallbackUrl} Name or service not known (customer.example.test:443)", records[0].RawResponse);
            using var db = Open(path);
            Assert.Equal("Name or service not known (customer.example.test:443)", (await db.InboundPartGroups.SingleAsync(TestContext.Current.CancellationToken)).LastError);
        }
    }
}
