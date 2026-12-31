using Flurl.Http.Testing;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

using Models;

using System.Net;
using System.Text;
using System.Text.Json;

namespace Messaging.Tests
{
    /// <summary>
    /// The call tracking text tap. Self-contained: a temporary SQLite file per test, every HTTP call faked with
    /// Flurl's HttpTest, no user secrets. Run with: dotnet test --filter FullyQualifiedName~CallTrackingTapTests
    /// </summary>
    public class CallTrackingTapTests : IDisposable
    {
        private const string TapUrl = "https://ct.example.test/v1/ingest/texts";
        private const string TapSecret = "ct-shared-test-secret";
        private const string Tracked = "2065550100";
        private const string Caller = "2065550177";
        private const string CustomerSecret = "customer-secret-must-not-leak";
        private const string CallbackUrl = "https://customer.example.test/callback";

        private readonly List<string> _paths = [];

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in _paths)
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }

        private async Task<MessagingContext> NewDbAsync()
        {
            string path = Path.Combine(Path.GetTempPath(), $"ct-tap-test-{Guid.NewGuid():N}.db");
            _paths.Add(path);
            var db = new MessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options) { DbPath = path };
            await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
            return db;
        }

        private static AppSettings Settings(bool configured = true) => new()
        {
            ConnectionStrings = new()
            {
                PComNetIncomingToken = "inbound-token",
                FirstPointOutboundMessageURL = "https://sms.example.test/send",
                FirstPointOutboundMMSMessageURL = "https://mms.example.test/send",
                CallTrackingTapURL = configured ? TapUrl : string.Empty,
                CallTrackingTapSecret = configured ? TapSecret : string.Empty,
            }
        };

        private static async Task TapAsync(MessagingContext db, string asDialed = Tracked)
        {
            db.CallTrackingTaps.Add(new CallTrackingTapNumber { AsDialed = asDialed, Enabled = true });
            await db.SaveChangesAsync();
        }

        private static async Task RegisterAsync(MessagingContext db)
        {
            db.ClientRegistrations.Add(new ClientRegistration { AsDialed = Tracked, CallbackUrl = CallbackUrl, ClientSecret = CustomerSecret });
            await db.SaveChangesAsync();
        }

        private static HttpContext InboundForm(string from, string to, string message)
        {
            var context = new DefaultHttpContext();
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["msisdn"] = from,
                ["to"] = to,
                ["message"] = message,
                ["serversecret"] = "vendor-secret",
            });
            return context;
        }

        private static string FirstPointOk() => JsonSerializer.Serialize(new FirstPointResponse { Response = new Response { Text = "OK", Code = 200 } });
        private static string FirstPointMmsOk() => JsonSerializer.Serialize(new FirstPointResponseMMS { Response = new Response { Text = "OK", Code = 200 } });

        private CallTrackingTapWorker Worker(AppSettings settings, Func<DateTime> clock, double jitter = 1.0)
            => new(NullLogger<CallTrackingTapWorker>.Instance, settings) { Clock = clock, Jitter = () => jitter };

        // ---- signing and backoff --------------------------------------------------------------------------------

        [Fact]
        public void SignatureMatchesTheCallTrackingServiceVector()
        {
            // HMAC-SHA256 over "1764936000\nPOST\n/v1/ingest/texts\n" + body. The same vector is asserted by
            // tests/test_tap_contract.py in accelerate-call-tracking (calltrack.poller.sign).
            byte[] body = Encoding.UTF8.GetBytes("{\"Id\":\"00000000-0000-0000-0000-000000000001\",\"Content\":\"hi\"}");
            Assert.Equal("7ae556b76274aa683bfb78b97069e59ce3d7cd759cbfb96021dc55d34376c810", CallTrackingTap.Sign(TapSecret, "POST", "/v1/ingest/texts", 1764936000, body));
            // Bound to the endpoint: another path or method gives another signature.
            Assert.NotEqual(CallTrackingTap.Sign(TapSecret, "POST", "/v1/ingest/texts", 1764936000, body), CallTrackingTap.Sign(TapSecret, "POST", "/v1/agent/routes", 1764936000, body));
            Assert.NotEqual(CallTrackingTap.Sign(TapSecret, "POST", "/v1/ingest/texts", 1764936000, body), CallTrackingTap.Sign(TapSecret, "PUT", "/v1/ingest/texts", 1764936000, body));
            Assert.Throws<ArgumentException>(() => CallTrackingTap.Sign("", "POST", "/v1/ingest/texts", 1764936000, body));
        }

        [Fact]
        public void BackoffDoublesFromTenSecondsUpToFifteenMinutesWithJitter()
        {
            var settings = new CallTrackingTapSettings();
            double[] expected = [10, 20, 40, 80, 160, 320, 640, 900, 900];
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], CallTrackingTap.Backoff(i + 1, 1.0, settings).TotalSeconds);
                Assert.Equal(expected[i] / 2, CallTrackingTap.Backoff(i + 1, 0.0, settings).TotalSeconds);
            }
            Assert.Equal(900, CallTrackingTap.Backoff(1000, 1.0, settings).TotalSeconds);
            Assert.InRange(CallTrackingTap.Backoff(3, 0.5, settings).TotalSeconds, 20, 40);
        }

        // ---- enqueue at the hook sites ----------------------------------------------------------------------------

        [Fact]
        public async Task OutboundSmsIsQueuedAfterTheVendorAcceptsIt()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo("https://sms.example.test/send").RespondWith(FirstPointOk());

            var result = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = "Thanks for calling", MediaURLs = [] }, false, Settings(), db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            var record = await db.Messages.SingleAsync(x => x.Succeeded, TestContext.Current.CancellationToken);
            var item = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(record.Id, item.MessageId);
            Assert.Equal(Tracked, item.AsDialed);
            var payload = JsonDocument.Parse(item.Payload).RootElement;
            Assert.Equal(record.Id.ToString(), payload.GetProperty("Id").GetString());
            Assert.Equal("Outgoing", payload.GetProperty("MessageSource").GetString());
            Assert.Equal("SMS", payload.GetProperty("MessageType").GetString());
            // Normalized like inbound copies (1NXXNXXXXXX), not the raw request numbers.
            Assert.Equal($"1{Tracked}", payload.GetProperty("From").GetString());
            Assert.Equal($"1{Caller}", payload.GetProperty("To").GetString());
            Assert.Equal("Thanks for calling", payload.GetProperty("Content").GetString());
            // Queuing never calls the tracking service inline.
            http.ShouldNotHaveCalled(TapUrl);
        }

        [Fact]
        public async Task OutboundLongTextMmsIsQueuedWithItsContent()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo("https://mms.example.test/send").RespondWith(FirstPointMmsOk());
            string text = new('a', 200);

            // A group text whose To has punctuation and the sender's own number in it.
            var result = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = $"1{Tracked}", To = $"{Caller},(206) 555-0178,{Tracked}", Message = text, MediaURLs = [] }, false, Settings(), db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            var record = await db.Messages.SingleAsync(x => x.Succeeded, TestContext.Current.CancellationToken);
            var item = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(record.Id, item.MessageId);
            var payload = JsonDocument.Parse(item.Payload).RootElement;
            Assert.Equal("MMS", payload.GetProperty("MessageType").GetString());
            Assert.Equal(text, payload.GetProperty("Content").GetString());
            Assert.Equal($"1{Caller}", payload.GetProperty("To").GetString());
            Assert.Equal(new[] { "12065550178" }, payload.GetProperty("AdditionalRecipients").EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToArray());
        }

        [Fact]
        public async Task OutboundMediaMmsIsQueuedWithoutMediaUrls()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo("https://media.example.test/*").RespondWith("jpegbytes");
            http.ForCallsTo("https://mms.example.test/send").RespondWith(FirstPointMmsOk());

            var result = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = "photo", MediaURLs = ["https://media.example.test/pic.jpg"] }, false, Settings(), db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            var item = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("MediaURLs", item.Payload);
            Assert.DoesNotContain("media.example.test", item.Payload);
            Assert.Equal("MMS", JsonDocument.Parse(item.Payload).RootElement.GetProperty("MessageType").GetString());
        }

        [Fact]
        public async Task DryRunsFailedSendsAndUntappedNumbersAreNotQueued()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo("https://sms.example.test/send").RespondWith(JsonSerializer.Serialize(new FirstPointResponse { Response = new Response { Text = "ERROR", Code = 400 } }));
            http.ForCallsTo("https://mms.example.test/send").RespondWith(FirstPointMmsOk());

            // Dry run on the MMS path, which would otherwise succeed.
            await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = new string('b', 200), MediaURLs = [] }, true, Settings(), db);
            // Vendor refused the SMS.
            await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = "refused", MediaURLs = [] }, false, Settings(), db);
            // A number that isn't tapped.
            await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = "2065550199", To = Caller, Message = new string('c', 200), MediaURLs = [] }, false, Settings(), db);
            // Tap not configured on this server.
            await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = new string('d', 200), MediaURLs = [] }, false, Settings(configured: false), db);

            Assert.Equal(0, await db.CallTrackingTapOutbox.CountAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task InboundSmsIsQueuedAfterTheCustomerCallbackWithoutTheClientSecret()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await RegisterAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");

            var result = await Endpoints.InboundSMSFirstPointComAsync(InboundForm(Caller, Tracked, "Do you handle probate?"), "inbound-token", Settings(), db);

            Assert.IsType<Ok<string>>(result.Result);
            // The customer still got the message, with their secret, exactly as before.
            http.ShouldHaveCalled(CallbackUrl).WithRequestBody($"*{CustomerSecret}*").Times(1);
            http.ShouldNotHaveCalled(TapUrl);

            var record = await db.Messages.SingleAsync(TestContext.Current.CancellationToken);
            Assert.True(record.Succeeded);
            var forwardedId = JsonDocument.Parse(record.ToForward).RootElement.GetProperty("Id").GetString();
            var item = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(forwardedId, item.MessageId.ToString());
            Assert.DoesNotContain(CustomerSecret, item.Payload);
            Assert.DoesNotContain("ClientSecret", item.Payload);
            var payload = JsonDocument.Parse(item.Payload).RootElement;
            Assert.Equal("Incoming", payload.GetProperty("MessageSource").GetString());
            Assert.Equal($"1{Tracked}", payload.GetProperty("To").GetString());
            Assert.Equal($"1{Caller}", payload.GetProperty("From").GetString());
            Assert.Equal("Do you handle probate?", payload.GetProperty("Content").GetString());
        }

        [Fact]
        public async Task InboundSmsToAnUnregisteredTrackingNumberIsQueued()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();

            var result = await Endpoints.InboundSMSFirstPointComAsync(InboundForm(Caller, Tracked, "Hello?"), "inbound-token", Settings(), db);

            // Not onboarded for texting: stored and answered 200, still copied to the tap.
            Assert.IsType<Ok<string>>(result.Result);
            Assert.Equal(1, await db.CallTrackingTapOutbox.CountAsync(TestContext.Current.CancellationToken));
            http.ShouldNotHaveMadeACall();
        }

        [Fact]
        public async Task InboundTestMessageIsNotQueued()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await RegisterAsync(db);
            using var http = new HttpTest();

            await Endpoints.InboundSMSFirstPointComAsync(InboundForm(Caller, Tracked, $"This is a test by Accelerate Networks to verify that {Tracked} is working correctly."), "inbound-token", Settings(), db);

            Assert.Equal(0, await db.CallTrackingTapOutbox.CountAsync(TestContext.Current.CancellationToken));
            http.ShouldNotHaveMadeACall();
        }

        [Fact]
        public async Task OutboundVerificationTestMessageIsNotQueued()
        {
            // GET /client/test sends this from the number to itself through SendMessageAsync (not a dry run).
            using var db = await NewDbAsync();
            await TapAsync(db);
            using var http = new HttpTest();
            http.ForCallsTo("https://sms.example.test/send").RespondWith(FirstPointOk());
            http.ForCallsTo("https://mms.example.test/send").RespondWith(FirstPointMmsOk());

            var result = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Tracked, Message = $"This is a test by Accelerate Networks to verify that {Tracked} is working correctly.", MediaURLs = [] }, false, Settings(), db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal(0, await db.CallTrackingTapOutbox.CountAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task InboundMmsWithoutPartsNeverCopiesTheVendorJsonOrItsAuthKey()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            const string authKey = "carrier-authkey-must-not-leak";
            string vendorJson = $"{{\"url\":\"https://mms.example.test/pickup?id=1\",\"authkey\":\"{authKey}\",\"files\":null}}";

            // With files null the MMS handler's toForward.Content is the vendor JSON itself. The handler passes the
            // extracted text (empty here); a site that forgot to would still be scrubbed.
            var asForwarded = new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = vendorJson, MessageType = MessageType.MMS };
            Assert.True(await CallTrackingTap.EnqueueInboundAsync(db, asForwarded, Settings(), string.Empty));
            var forgot = new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = vendorJson, MessageType = MessageType.MMS };
            Assert.True(await CallTrackingTap.EnqueueInboundAsync(db, forgot, Settings()));

            var items = await db.CallTrackingTapOutbox.ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, items.Count);
            Assert.All(items, item =>
            {
                Assert.DoesNotContain(authKey, item.Payload);
                Assert.DoesNotContain("authkey", item.Payload, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(string.Empty, JsonDocument.Parse(item.Payload).RootElement.GetProperty("Content").GetString());
            });
        }

        [Fact]
        public async Task InboundMmsCopiesCarryTheExtractedTextNotThePartNames()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            var message = new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "part-001.SMIL,part-002.txt,part-003.jpg", MessageType = MessageType.MMS };

            Assert.True(await CallTrackingTap.EnqueueInboundAsync(db, message, Settings(), "A long text\nwith a photo caption"));

            var payload = JsonDocument.Parse((await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken)).Payload).RootElement;
            Assert.Equal("A long text\nwith a photo caption", payload.GetProperty("Content").GetString());
            Assert.DoesNotContain("part-00", payload.GetRawText());
        }

        [Fact]
        public void CarrierCredentialsAreScrubbedFromAnyContent()
        {
            Assert.Equal(string.Empty, CallTrackingTap.ScrubCredentials("{\"url\":\"https://x.example.test/p\",\"authkey\":\"secret1\",\"files\":\"a.txt\"}"));
            Assert.Equal(string.Empty, CallTrackingTap.ScrubCredentials("  {\"AuthKey\": \"secret2\"}"));
            Assert.Equal("see https://x.example.test/p?id=1&authkey=[redacted]&file=a.txt", CallTrackingTap.ScrubCredentials("see https://x.example.test/p?id=1&authkey=secret3&file=a.txt"));
            Assert.Equal("Do you handle probate?", CallTrackingTap.ScrubCredentials("Do you handle probate?"));
            Assert.Equal(string.Empty, CallTrackingTap.ScrubCredentials(null));
        }

        [Fact]
        public async Task ABrokenOutboxNeverChangesCustomerDelivery()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await RegisterAsync(db);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE CallTrackingTapOutbox", TestContext.Current.CancellationToken);
            using var http = new HttpTest();
            http.ForCallsTo(CallbackUrl).RespondWith("ok");
            http.ForCallsTo("https://sms.example.test/send").RespondWith(FirstPointOk());

            var inbound = await Endpoints.InboundSMSFirstPointComAsync(InboundForm(Caller, Tracked, "still delivered"), "inbound-token", Settings(), db);
            var outbound = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = Tracked, To = Caller, Message = "still sent", MediaURLs = [] }, false, Settings(), db);

            Assert.IsType<Ok<string>>(inbound.Result);
            Assert.IsType<Ok<SendMessageResponse>>(outbound.Result);
            http.ShouldHaveCalled(CallbackUrl).Times(1);
            Assert.Equal(2, await db.Messages.CountAsync(x => x.Succeeded, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task TheSameMessageIdIsQueuedOnce()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            var message = new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "replayed", ClientSecret = CustomerSecret };

            Assert.True(await CallTrackingTap.EnqueueInboundAsync(db, message, Settings()));
            Assert.False(await CallTrackingTap.EnqueueInboundAsync(db, message, Settings()));
            Assert.Equal(1, await db.CallTrackingTapOutbox.CountAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task ADisabledTapIsNotQueued()
        {
            using var db = await NewDbAsync();
            var set = await CallTrackingTap.SetTapAsync(Tracked, true, db);
            Assert.IsType<Ok<CallTrackingTapNumber>>(set.Result);
            await CallTrackingTap.SetTapAsync($"+1{Tracked}", false, db);
            Assert.Equal(1, await db.CallTrackingTaps.CountAsync(TestContext.Current.CancellationToken));

            Assert.False(await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = Caller, To = Tracked }, Settings()));
        }

        // ---- delivery worker --------------------------------------------------------------------------------------

        [Fact]
        public async Task WorkerPostsTheStoredBytesSignedAtSendTime()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "hi" }, Settings());
            var item = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            var now = DateTime.UtcNow.AddSeconds(1);
            using var http = new HttpTest();
            http.RespondWith("{\"tracked\":true}");

            await Worker(Settings(), () => now).ProcessOnceAsync(db, TestContext.Current.CancellationToken);

            long ts = new DateTimeOffset(now).ToUnixTimeSeconds();
            string signature = CallTrackingTap.Sign(TapSecret, "POST", "/v1/ingest/texts", ts, Encoding.UTF8.GetBytes(item.Payload));
            http.ShouldHaveCalled(TapUrl).WithVerb(HttpMethod.Post).WithHeader("X-CT-Timestamp", ts.ToString())
                .WithHeader("X-CT-Signature", signature).WithRequestBody(item.Payload).Times(1);
            await db.Entry(item).ReloadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(CallTrackingTapStatus.Delivered, item.Status);
            Assert.Equal(0, CallTrackingTap.Pending.Value);
        }

        [Fact]
        public async Task ADownEndpointGetsOneProbePerBackoffWindow()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            for (int i = 0; i < 3; i++)
            {
                await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = $"m{i}" }, Settings());
            }
            var now = DateTime.UtcNow;
            var worker = Worker(Settings(), () => now);
            using var http = new HttpTest();
            http.RespondWith("down", 503).RespondWith("down", 503).SimulateException(new HttpRequestException("refused")).RespondWith("{}", 200);

            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            http.ShouldHaveCalled(TapUrl).Times(1);
            Assert.Equal(1, CallTrackingTap.ConsecutiveFailures.WithLabels("ct.example.test").Value);
            Assert.Equal(3, CallTrackingTap.Pending.Value);

            // Inside the 10 s window nothing is sent, however many copies are due.
            now = now.AddSeconds(9);
            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            http.ShouldHaveCalled(TapUrl).Times(1);

            // One probe after the window, then the next window doubles to 20 s.
            now = now.AddSeconds(2);
            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            http.ShouldHaveCalled(TapUrl).Times(2);
            now = now.AddSeconds(19);
            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            http.ShouldHaveCalled(TapUrl).Times(2);
            now = now.AddSeconds(2);
            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            http.ShouldHaveCalled(TapUrl).Times(3);
            Assert.Equal(3, CallTrackingTap.ConsecutiveFailures.WithLabels("ct.example.test").Value);

            // Only the endpoint backs off: a failed copy is not pushed back on its own, so after recovery the oldest
            // copy goes first instead of waiting out a private delay (out of order, and a false Stuck alert).
            var tried = await db.CallTrackingTapOutbox.AsNoTracking().Where(x => x.Attempts > 0).ToListAsync(TestContext.Current.CancellationToken);
            Assert.All(tried, x => Assert.True(x.NextAttemptUTC <= now && x.LastError.Length > 0));
            Assert.DoesNotContain(tried, x => x.LastError.Contains(TapSecret));
            Assert.Equal(0, CallTrackingTap.Overdue.Value);          // waiting in a backoff window is not stuck

            // Recovery: the probe right after the 40 s window succeeds and the whole queue drains in that pass.
            now = now.AddSeconds(41);
            await worker.ProcessOnceAsync(db, TestContext.Current.CancellationToken);
            Assert.Equal(3, await db.CallTrackingTapOutbox.CountAsync(x => x.Status == CallTrackingTapStatus.Delivered, TestContext.Current.CancellationToken));
            Assert.Equal(0, CallTrackingTap.ConsecutiveFailures.WithLabels("ct.example.test").Value);
            Assert.Equal(0, CallTrackingTap.Pending.Value);
        }

        [Fact]
        public async Task ARejectedCopyIsFailedWithoutBlockingTheQueue()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "bad", DateReceivedUTC = DateTime.UtcNow.AddSeconds(-2) }, Settings());
            await Task.Delay(5, TestContext.Current.CancellationToken);
            await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "good" }, Settings());
            using var http = new HttpTest();
            http.RespondWith("invalid JSON", (int)HttpStatusCode.BadRequest).RespondWith("{}", 200);

            await Worker(Settings(), () => DateTime.UtcNow).ProcessOnceAsync(db, TestContext.Current.CancellationToken);

            http.ShouldHaveCalled(TapUrl).Times(2);
            var rows = await db.CallTrackingTapOutbox.AsNoTracking().OrderBy(x => x.DateCreatedUTC).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(CallTrackingTapStatus.Failed, rows[0].Status);
            Assert.Equal(CallTrackingTapStatus.Delivered, rows[1].Status);
            Assert.Equal(0, CallTrackingTap.ConsecutiveFailures.WithLabels("ct.example.test").Value);
        }

        [Fact]
        public async Task OldCopiesExpireWithoutBeingSent()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "old" }, Settings());
            var now = DateTime.UtcNow.AddHours(73);
            double before = CallTrackingTap.Expired.Value;
            using var http = new HttpTest();

            await Worker(Settings(), () => now).ProcessOnceAsync(db, TestContext.Current.CancellationToken);

            http.ShouldNotHaveMadeACall();
            Assert.Equal(CallTrackingTapStatus.Expired, (await db.CallTrackingTapOutbox.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).Status);
            Assert.Equal(before + 1, CallTrackingTap.Expired.Value);
            Assert.Equal(0, CallTrackingTap.Pending.Value);
        }

        [Fact]
        public async Task PendingAgeIsReportedForTheOldestCopy()
        {
            using var db = await NewDbAsync();
            await TapAsync(db);
            await CallTrackingTap.EnqueueInboundAsync(db, new ForwardedMessage { From = $"1{Caller}", To = $"1{Tracked}", Content = "waiting" }, Settings());
            var created = (await db.CallTrackingTapOutbox.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).DateCreatedUTC;
            var now = created.AddMinutes(11);
            using var http = new HttpTest();
            http.RespondWith("down", 502);

            await Worker(Settings(), () => now).ProcessOnceAsync(db, TestContext.Current.CancellationToken);

            Assert.Equal(1, CallTrackingTap.Pending.Value);
            Assert.InRange(CallTrackingTap.OldestPendingAge.Value, 659, 661);
        }

        // ---- /metrics access --------------------------------------------------------------------------------------

        [Fact]
        public void MetricsNeedTheTokenOrAnAllowedAddress()
        {
            static HttpContext Request(string ip, string? bearer = null)
            {
                var context = new DefaultHttpContext();
                context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                if (bearer is not null)
                {
                    context.Request.Headers.Authorization = $"Bearer {bearer}";
                }
                return context;
            }

            const string allowed = "198.51.100.10, 2001:db8::10";
            Assert.False(MetricsAccess.IsAllowed(Request("203.0.113.9"), "", ""));
            Assert.False(MetricsAccess.IsAllowed(Request("127.0.0.1"), "", ""));
            Assert.False(MetricsAccess.IsAllowed(Request("203.0.113.9", "wrong"), "right-token", allowed));
            Assert.True(MetricsAccess.IsAllowed(Request("203.0.113.9", "right-token"), "right-token", allowed));
            Assert.True(MetricsAccess.IsAllowed(Request("198.51.100.10"), "", allowed));
            Assert.True(MetricsAccess.IsAllowed(Request("::ffff:198.51.100.10"), "", allowed));
            Assert.True(MetricsAccess.IsAllowed(Request("2001:db8::10"), "", allowed));
        }
    }
}
