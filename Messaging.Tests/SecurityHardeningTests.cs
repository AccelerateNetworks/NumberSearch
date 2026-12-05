using Flurl.Http.Testing;

using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Models;

using System.Net;

namespace Messaging.Tests
{
    [Collection("NonMmsFallbackState")]
    public class SecurityHardeningTests
    {
        private sealed class InMemoryMessagingContext(DbContextOptions<MessagingContext> options) : MessagingContext(options)
        {
            protected override void OnConfiguring(DbContextOptionsBuilder options) { }
        }

        [Fact]
        public void UnsubscribeTokenRejectsEmptySecret()
        {
            Assert.Throws<ArgumentException>(() => UnsubscribeToken.Make("", "user@example.com", "12065551234"));
            Assert.Throws<ArgumentException>(() => UnsubscribeToken.Make("   ", "user@example.com", "12065551234"));
            var token = UnsubscribeToken.Make("real-secret", "user@example.com", "12065551234");
            Assert.Null(UnsubscribeToken.Verify("", token));
            Assert.Null(UnsubscribeToken.Verify("   ", token));
            Assert.Null(UnsubscribeToken.Verify("real-secret", ""));
        }

        [Theory]
        [InlineData("https://ct.example.test/v1/ingest/texts", true)]
        [InlineData("http://127.0.0.1:8080/v1/ingest/texts", true)]
        [InlineData("http://localhost:8080/v1/ingest/texts", true)]
        [InlineData("http://ct.example.test/v1/ingest/texts", false)]
        [InlineData("ftp://ct.example.test/v1/ingest/texts", false)]
        [InlineData("not-a-url", false)]
        [InlineData("", false)]
        public void CallTrackingTapAndSuppressionRequireHttpsOrLoopback(string url, bool expected)
        {
            Assert.Equal(expected, CallTrackingTap.IsAllowedEndpointUrl(url));
            Assert.Equal(expected, HttpSuppressionChecker.IsAllowedApiUrl(url));
        }

        [Fact]
        public async Task SuppressionCheckerRefusesPlainHttpRemoteEndpointWithoutCallingNetwork()
        {
            bool called = false;
            var handler = new FakeHttpHandler(_ => { called = true; return new HttpResponseMessage(HttpStatusCode.OK); });
            var checker = new HttpSuppressionChecker(
                new TextsMailSettings { SuppressionApiUrl = "http://mail.example.test/v1/" },
                "top-secret-token",
                new HttpClient(handler));

            var result = await checker.CheckAsync("user@example.com", "12065551234", TestContext.Current.CancellationToken);

            Assert.False(called);
            Assert.True(result.LookupFailed);
            Assert.False(result.Suppressed);
        }

        [Theory]
        [InlineData("no-at-sign")]
        [InlineData("@example.com")]
        [InlineData("user@")]
        [InlineData("")]
        public void VerpReturnPathHandlesMalformedRecipients(string recipient)
        {
            Assert.Equal("bounces@bounces.example.test", EmailComposer.VerpReturnPath("bounces.example.test", recipient));
        }

        [Fact]
        public void SafeAttachmentPathRejectsTraversalAndRelativePaths()
        {
            Assert.False(EmailComposer.IsSafeAttachmentPath("relative/file.jpg"));
            Assert.False(EmailComposer.IsSafeAttachmentPath("/var/www/../etc/passwd"));
            Assert.False(EmailComposer.IsSafeAttachmentPath(""));
            Assert.True(EmailComposer.IsSafeAttachmentPath("/var/www/Messaging/part-001.jpg"));
        }

        [Fact]
        public void AttachmentPathsPreserveCommasAndLegacyRows()
        {
            var encoded = System.Text.Json.JsonSerializer.Serialize(new[] { "/var/www/a,b.jpg", "/var/www/c.png" });
            Assert.Equal(["/var/www/a,b.jpg", "/var/www/c.png"], EmailDigestWorker.ParseAttachmentPaths(encoded));
            Assert.Equal(["/var/www/a.jpg", "/var/www/b.png"], EmailDigestWorker.ParseAttachmentPaths("/var/www/a.jpg,/var/www/b.png"));
            Assert.Empty(EmailDigestWorker.ParseAttachmentPaths(""));
        }

        [Fact]
        public async Task EnqueueDigestIgnoresNonHttpCallbackSchemes()
        {
            using var conn = new SqliteConnection("Data Source=:memory:");
            conn.Open();
            using var db = new InMemoryMessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite(conn).Options);
            db.Database.EnsureCreated();

            var client = new ClientRegistration { AsDialed = "2065550100", Email = "u@example.com", CallbackUrl = "javascript:alert(1)" };
            var msg = new ForwardedMessage { From = "12065550199", To = "12065550100", Content = "hi", DateReceivedUTC = DateTime.UtcNow };
            await EmailDigestOutbox.EnqueueAsync(db, client, msg, Guid.NewGuid(), ["/var/www/a,b.jpg"]);

            var row = await db.EmailDigestItems.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(string.Empty, row.WebTextingUrl);
            Assert.Equal(["/var/www/a,b.jpg"], EmailDigestWorker.ParseAttachmentPaths(row.AttachmentPaths));
        }

        [Fact]
        public async Task NonMmsSmsFallbackEnqueuesOutboundCallTrackingCopy()
        {
            NonMmsFallback.ClearCache();
            NonMmsFallback.Clock = TimeProvider.System;
            using var conn = new SqliteConnection("Data Source=:memory:");
            conn.Open();
            using var db = new InMemoryMessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite(conn).Options);
            db.Database.EnsureCreated();
            db.CallTrackingTaps.Add(new CallTrackingTapNumber { AsDialed = "7206169975", Enabled = true });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            using var http = new HttpTest();
            http.ForCallsTo("https://mms.example.test/MMS_Send").RespondWith("""{"0": {"code": 404, "subcode": -57, "text": "No route: Destination not MMS enabled", "developertext": "Generic Error", "dlrid": "1"}}""");
            http.ForCallsTo("https://lrn.bulkcnam.com/*").RespondWith("""{"tn":"19703878324","lrn":"17202954975","ocn":"078F","lec":"BANDWIDTH.COM CLEC, LLC - CO","spid":"979E"}""");
            http.ForCallsTo("https://sms.example.test/v1/retailsendmessage").RespondWith("""{"response":{"code":0,"developertext":"","dlrid":"1","subcode":0,"text":"OK"}}""");

            var settings = new AppSettings
            {
                ConnectionStrings = new AppSettings.Connectionstrings
                {
                    PComNetUsername = "u",
                    PComNetPassword = "p",
                    FirstPointOutboundMessageURL = "https://sms.example.test/v1/retailsendmessage",
                    FirstPointOutboundMMSMessageURL = "https://mms.example.test/MMS_Send",
                    BulkVSAPIKEY = "test-key",
                    NonMmsFallback = "On",
                    CallTrackingTapURL = "https://ct.example.test/v1/ingest/texts",
                    CallTrackingTapSecret = "tap-secret",
                }
            };
            var body = string.Join(' ', Enumerable.Repeat("word", 400))[..400];
            var result = await Endpoints.SendMessageAsync(new SendMessageRequest { MSISDN = "17206169975", To = "19703878324", Message = body }, false, settings, db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            var tapItem = await db.CallTrackingTapOutbox.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal("7206169975", tapItem.AsDialed);
            Assert.Contains(body, tapItem.Payload);
        }

        private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(fn(request));
        }
    }
}
