using Microsoft.EntityFrameworkCore;

using MimeKit;

using Models;

namespace Messaging.Tests
{
    public class TextsMailTests
    {
        private const string Secret = "test-secret";
        // Same vector is asserted in texts-mail tests/test_textsmail.py.
        private const string Vector = "v1.Y3VzdG9tZXJAZXhhbXBsZS5jb218MTIwNjU1NTEyMzQ.EH7NEgojYCBs51H4PYUae15ltESUFLknUK0odBNbqlc";
        private const string Texter = "12065550100";
        private const string Dialed = "14255550199";

        private static TextsMailSettings Settings(Action<TextsMailSettings>? change = null)
        {
            var s = new TextsMailSettings
            {
                UnsubscribeBaseUrl = "https://mail.texts.acceleratenetworks.com/u/",
                ReturnPathDomain = "bounces.texts.acceleratenetworks.com",
            };
            change?.Invoke(s);
            return s;
        }

        private static DigestEntry Entry(string content, int minute) =>
            new(Guid.NewGuid(), new DateTime(2026, 12, 5, 12, minute, 0, DateTimeKind.Utc), content, []);

        private static MimeMessage Forward(TextsMailSettings settings, params DigestEntry[] entries) =>
            EmailComposer.BuildForward(settings, Secret, "texts@texts.acceleratenetworks.com", "customer@example.com", Texter, Dialed, "4255550199",
                "https://pbx.example.com", entries);

        [Fact]
        public void TokenMatchesPythonVector()
        {
            Assert.Equal(Vector, UnsubscribeToken.Make(Secret, "Customer@Example.com", "12065551234"));
            Assert.Equal(("customer@example.com", "12065551234"), UnsubscribeToken.Verify(Secret, Vector));
            Assert.Null(UnsubscribeToken.Verify("other", Vector));
            Assert.Null(UnsubscribeToken.Verify(Secret, Vector[..^2] + "AA"));
            Assert.Null(UnsubscribeToken.Verify(Secret, "garbage"));
        }

        [Fact]
        public void ForwardHasOneClickUnsubscribeAndThreadingHeaders()
        {
            var message = Forward(Settings(), Entry("hello", 1));
            Assert.Equal($"New text message from {Texter} to {Dialed}", message.Subject);
            Assert.Equal($"{Texter}@texts.acceleratenetworks.com", message.From.Mailboxes.Single().Address);
            Assert.StartsWith($"sms.{Texter}.{Dialed}.", message.MessageId);
            Assert.Equal($"sms.{Texter}.{Dialed}@texts.acceleratenetworks.com", message.InReplyTo);
            Assert.Contains($"sms.{Texter}.{Dialed}@texts.acceleratenetworks.com", message.References);
            Assert.Equal("List-Unsubscribe=One-Click", message.Headers["List-Unsubscribe-Post"]);
            var unsubscribe = message.Headers["List-Unsubscribe"];
            Assert.StartsWith("<https://mail.texts.acceleratenetworks.com/u/v1.", unsubscribe);
            var token = unsubscribe!.Trim('<', '>').Split("/u/")[1];
            Assert.Equal(("customer@example.com", Dialed), UnsubscribeToken.Verify(Secret, token));
            Assert.Equal("auto-generated", message.Headers["Auto-Submitted"]);
            Assert.Contains("Stop emailing texts", message.HtmlBody);
            Assert.Contains("hello", message.TextBody!);
        }

        [Fact]
        public void NoUnsubscribeHeaderUntilConfigured()
        {
            var message = Forward(Settings(s => s.UnsubscribeBaseUrl = ""), Entry("hello", 1));
            Assert.False(message.Headers.Contains("List-Unsubscribe"));
            Assert.False(message.Headers.Contains("List-Unsubscribe-Post"));
        }

        [Fact]
        public void DigestKeepsOrderAndEncodesHtml()
        {
            var message = Forward(Settings(), Entry("third", 3), Entry("<script>alert(1)</script>", 1), Entry("second", 2));
            var html = message.HtmlBody!;
            Assert.DoesNotContain("<script>", html);
            Assert.Contains("&lt;script&gt;", html);
            Assert.True(html.IndexOf("&lt;script") < html.IndexOf("second") && html.IndexOf("second") < html.IndexOf("third"));
            Assert.Contains("3 text messages", message.TextBody!);
        }

        [Fact]
        public void ReplyRoutesByReferencesEvenWithEditedSubject()
        {
            var forward = Forward(Settings(), Entry("hello", 1));
            var reply = new MimeMessage { Subject = "Re: whatever I typed", InReplyTo = forward.MessageId };
            reply.References.Add(forward.InReplyTo!);
            reply.References.Add(forward.MessageId!);
            reply.From.Add(MailboxAddress.Parse("customer@example.com"));
            reply.To.Add(MailboxAddress.Parse($"{Texter}@texts.acceleratenetworks.com"));
            reply.Body = new TextPart("plain") { Text = "Sounds good, see you at 5\nsecond line\n\nOn Sat, Dec 5, 2026 at 12:01 PM Text from 12065550100 wrote:\n> hello\n" };
            var parsed = InboundEmailParser.Parse(reply);
            Assert.NotNull(parsed);
            Assert.Equal(Dialed, parsed.Value.To);
            Assert.Equal(Texter, parsed.Value.From);
            Assert.Equal("Sounds good, see you at 5\nsecond line", parsed.Value.Content);
            Assert.Equal("customer@example.com", parsed.Value.SenderAddress);
        }

        [Fact]
        public void WrappedGmailAttributionIsNotTexted()
        {
            var body = "Running late, 10 min\n\nOn Sat, Dec 5, 2026 at 12:01 PM Text from 12065550100 <\n12065550100@texts.acceleratenetworks.com> wrote:\n\n> hello\n";
            Assert.Equal("Running late, 10 min", InboundEmailParser.ReplyText(body));
            var outlook = "Yes\n\nOn Saturday, December 5, 2026 12:01 PM, Text from 12065550100\n<12065550100@texts.acceleratenetworks.com>\nwrote:\n> hello";
            Assert.Equal("Yes", InboundEmailParser.ReplyText(outlook));
            // A reply that merely starts with "On" is kept.
            Assert.Equal("On my way\nsee you soon", InboundEmailParser.ReplyText("On my way\nsee you soon\n"));
        }

        [Fact]
        public void MmsParagraphsBecomePlainText()
        {
            Assert.Equal("first part\nsecond & third", EmailDigestOutbox.PlainFromParagraphs("<p>first part</p><p>second &amp; third</p>"));
        }

        [Fact]
        public void ReplyFallsBackToOldSubjectFormat()
        {
            // Replies to emails sent before this change carry no sms.* Message-ID.
            var reply = new MimeMessage { Subject = $"Re: New text message from {Texter} to {Dialed}" };
            reply.From.Add(MailboxAddress.Parse("customer@example.com"));
            reply.Body = new TextPart("plain") { Text = "ok\n-- \nCustomer Signature\n" };
            var parsed = InboundEmailParser.Parse(reply);
            Assert.NotNull(parsed);
            Assert.Equal((Dialed, Texter, "ok"), (parsed.Value.To, parsed.Value.From, parsed.Value.Content));
        }

        [Fact]
        public void UnroutableOrEmptyRepliesAreRejected()
        {
            var noRoute = new MimeMessage { Subject = "hello there" };
            noRoute.Body = new TextPart("plain") { Text = "hi" };
            Assert.Null(InboundEmailParser.Parse(noRoute));

            var onlyQuote = new MimeMessage { Subject = $"Re: New text message from {Texter} to {Dialed}" };
            onlyQuote.Body = new TextPart("plain") { Text = "> quoted only\n" };
            Assert.Null(InboundEmailParser.Parse(onlyQuote));
        }

        [Fact]
        public void HtmlOnlyReplyIsReadable()
        {
            var reply = new MimeMessage { Subject = $"RE: New text message from {Texter} to {Dialed}" };
            reply.Body = new TextPart("html") { Text = "<div>Yes &amp; thanks</div><div>From: Text from someone</div>" };
            Assert.Equal("Yes & thanks", InboundEmailParser.Parse(reply)?.Content);
        }

        [Fact]
        public void VerpReturnPath()
        {
            Assert.Equal("bounces+bob.smith=example.co.uk@bounces.texts.acceleratenetworks.com",
                EmailComposer.VerpReturnPath("bounces.texts.acceleratenetworks.com", "Bob.Smith@Example.co.uk"));
            var longAddress = new string('a', 60) + "@example.com";
            Assert.Equal("bounces@bounces.texts.acceleratenetworks.com", EmailComposer.VerpReturnPath("bounces.texts.acceleratenetworks.com", longAddress));
        }

        [Fact]
        public void WarmupRouteIsStableAndProportional()
        {
            Assert.Equal(SmtpRoute.Primary, MailTransport.ChooseRoute(Settings(s => s.NewServerPercent = 50), "a@example.com"));
            var all = Settings(s => { s.NewSmtpHost = "mail.texts.acceleratenetworks.com"; s.NewServerPercent = 100; });
            Assert.Equal(SmtpRoute.New, MailTransport.ChooseRoute(all, "a@example.com"));
            var quarter = Settings(s => { s.NewSmtpHost = "mail.texts.acceleratenetworks.com"; s.NewServerPercent = 25; });
            int onNew = Enumerable.Range(0, 4000).Count(i => MailTransport.ChooseRoute(quarter, $"user{i}@example.com") == SmtpRoute.New);
            Assert.InRange(onNew, 850, 1150);
            Assert.Equal(MailTransport.ChooseRoute(quarter, "Same@Example.com"), MailTransport.ChooseRoute(quarter, "same@example.com"));
        }

        private static EmailDigestItem Item(DateTime created, string texter = Texter) => new()
        {
            ClientEmail = "customer@example.com", Dialed = Dialed, Texter = texter, Content = "x",
            CreatedUtc = created, ReceivedUtc = created, NextAttemptUtc = created,
        };

        [Fact]
        public void PlannerSendsFirstAtOnceThenBatchesFollowUps()
        {
            var settings = Settings();
            var t0 = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var first = Item(t0);
            Assert.Single(DigestPlanner.SelectDue([first], new Dictionary<string, DateTime>(), t0, settings));

            var lastSent = new Dictionary<string, DateTime> { [first.ConversationKey] = t0 };
            var followUps = new[] { Item(t0.AddSeconds(10)), Item(t0.AddSeconds(30)) };
            Assert.Empty(DigestPlanner.SelectDue(followUps, lastSent, t0.AddSeconds(60), settings));
            var due = DigestPlanner.SelectDue(followUps, lastSent, t0.AddSeconds(120), settings);
            Assert.Single(due);
            Assert.Equal(2, due[0].Count);

            // A different texter is its own conversation.
            Assert.Single(DigestPlanner.SelectDue([Item(t0.AddSeconds(5), "12065550111")], lastSent, t0.AddSeconds(6), settings));
        }

        [Fact]
        public void PlannerFlushesAtMaxAndSplitsLargeBacklogs()
        {
            var settings = Settings(s => s.DigestMaxMessages = 3);
            var t0 = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var key = Item(t0).ConversationKey;
            var items = Enumerable.Range(0, 7).Select(i => Item(t0.AddSeconds(i))).ToList();
            var due = DigestPlanner.SelectDue(items, new Dictionary<string, DateTime> { [key] = t0 }, t0.AddSeconds(10), settings);
            Assert.Equal([3, 3, 1], due.Select(g => g.Count));
        }

        [Fact]
        public void PlannerWithoutImmediateFirstWaitsForTheWindow()
        {
            var settings = Settings(s => s.DigestSendFirstImmediately = false);
            var t0 = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            Assert.Empty(DigestPlanner.SelectDue([Item(t0)], new Dictionary<string, DateTime>(), t0.AddSeconds(119), settings));
            Assert.Single(DigestPlanner.SelectDue([Item(t0)], new Dictionary<string, DateTime>(), t0.AddSeconds(120), settings));
        }

        private sealed class Clock(DateTime now) : TimeProvider
        {
            public DateTime Now { get; set; } = now;
            public override DateTimeOffset GetUtcNow() => new(Now);
        }

        private sealed class FakeSuppression(Func<string, string, bool> rule) : ISuppressionChecker
        {
            public Task<SuppressionResult> CheckAsync(string email, string scope, CancellationToken ct) =>
                Task.FromResult(new SuppressionResult(rule(email, scope), "unsubscribe", false));
        }

        [Fact]
        public async Task WorkerBatchesThreadsAndHonorsSuppression()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"textsmail-test-{Guid.NewGuid():N}.db");
            MessagingContext NewDb()
            {
                // MessagingContext.OnConfiguring reads DbPath, so point it at a throwaway file before first use.
                var db = new MessagingContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options) { DbPath = dbPath };
                return db;
            }
            try
            {
                using (var db = NewDb()) { await db.Database.MigrateAsync(TestContext.Current.CancellationToken); }

                var appSettings = new AppSettings { TextsMail = Settings() };
                appSettings.ConnectionStrings.TextsMailUnsubscribeSecret = Secret;
                appSettings.ConnectionStrings.EmailUsername = "texts@texts.acceleratenetworks.com";
                // Real time: rows get CreatedUtc from the system clock when queued.
                var t0 = DateTime.UtcNow.AddTicks(-(DateTime.UtcNow.Ticks % TimeSpan.TicksPerSecond));
                var clock = new Clock(t0);
                var sent = new List<MimeMessage>();
                var worker = new EmailDigestWorker(appSettings, new FakeSuppression((email, scope) => email == "gone@example.com"), NewDb,
                    (m, ct) => { sent.Add(m); return Task.CompletedTask; }, clock);

                var client = new ClientRegistration { AsDialed = "4255550199", Email = "customer@example.com", CallbackUrl = "https://pbx.example.com/app/sms" };
                async Task Text(string content, DateTime at, ClientRegistration c)
                {
                    using var db = NewDb();
                    var record = new MessageRecord { From = Texter, To = Dialed, Content = content, DateReceivedUTC = at };
                    db.Messages.Add(record);
                    await db.SaveChangesAsync();
                    await EmailDigestOutbox.EnqueueAsync(db, c, new ForwardedMessage { From = Texter, To = Dialed, Content = content, DateReceivedUTC = at }, record.Id, null);
                }

                await Text("one", t0, client);
                Assert.Equal(1, await worker.RunOnceAsync(TestContext.Current.CancellationToken));
                await Text("two", t0.AddSeconds(20), client);
                await Text("three", t0.AddSeconds(40), client);
                clock.Now = t0.AddSeconds(60);
                Assert.Equal(0, await worker.RunOnceAsync(TestContext.Current.CancellationToken));
                clock.Now = t0.AddSeconds(121);
                Assert.Equal(1, await worker.RunOnceAsync(TestContext.Current.CancellationToken));

                Assert.Equal(2, sent.Count);
                Assert.Contains("one", sent[0].TextBody);
                Assert.Contains("two", sent[1].TextBody);
                Assert.Contains("three", sent[1].TextBody);
                Assert.Equal(sent[0].InReplyTo, sent[1].InReplyTo);
                Assert.Equal(sent[0].Subject, sent[1].Subject);

                var suppressedClient = new ClientRegistration { AsDialed = "4255550199", Email = "gone@example.com", CallbackUrl = "https://pbx.example.com" };
                await Text("four", t0.AddSeconds(130), suppressedClient);
                clock.Now = t0.AddSeconds(131);
                await worker.RunOnceAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, sent.Count);

                using var check = NewDb();
                Assert.Equal(3, await check.Messages.CountAsync(x => x.ForwardedToEmail, TestContext.Current.CancellationToken));
                Assert.Equal(EmailDigestStatus.Suppressed, (await check.EmailDigestItems.SingleAsync(x => x.ClientEmail == "gone@example.com", TestContext.Current.CancellationToken)).Status);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" }) { File.Delete(f); }
            }
        }

        [Fact]
        public async Task WorkerRetriesThenGivesUp()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"textsmail-test-{Guid.NewGuid():N}.db");
            MessagingContext NewDb() => new(new DbContextOptionsBuilder<MessagingContext>().UseSqlite().Options) { DbPath = dbPath };
            try
            {
                using (var db = NewDb()) { await db.Database.MigrateAsync(TestContext.Current.CancellationToken); }
                var appSettings = new AppSettings { TextsMail = Settings(s => s.MaxSendAttempts = 2) };
                // Real time: rows get CreatedUtc from the system clock when queued.
                var t0 = DateTime.UtcNow.AddTicks(-(DateTime.UtcNow.Ticks % TimeSpan.TicksPerSecond));
                var clock = new Clock(t0);
                int attempts = 0;
                var worker = new EmailDigestWorker(appSettings, new FakeSuppression((_, _) => false), NewDb,
                    (m, ct) => { attempts++; throw new IOException("connection refused"); }, clock);
                using (var db = NewDb())
                {
                    await EmailDigestOutbox.EnqueueAsync(db, new ClientRegistration { Email = "customer@example.com", AsDialed = "4255550199" },
                        new ForwardedMessage { From = Texter, To = Dialed, Content = "hi", DateReceivedUTC = t0 }, Guid.NewGuid(), null);
                }
                await worker.RunOnceAsync(TestContext.Current.CancellationToken);
                clock.Now = t0.AddSeconds(10);
                await worker.RunOnceAsync(TestContext.Current.CancellationToken); // still backing off
                Assert.Equal(1, attempts);
                clock.Now = t0.AddMinutes(5);
                await worker.RunOnceAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, attempts);
                using var check = NewDb();
                var item = await check.EmailDigestItems.SingleAsync(TestContext.Current.CancellationToken);
                Assert.Equal(EmailDigestStatus.Failed, item.Status);
                Assert.Contains("connection refused", item.LastError);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" }) { File.Delete(f); }
            }
        }
    }
}
