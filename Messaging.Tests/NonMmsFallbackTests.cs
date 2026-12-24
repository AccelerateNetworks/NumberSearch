using Flurl.Http.Testing;

using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Models;

namespace Messaging.Tests
{
    // These tests never reach a real vendor: SMS splitting and the fallback decision are pure, and the end to end tests
    // fake every HTTP call with Flurl's HttpTest and use an in-memory SQLite database.

    public class SmsSplitting
    {
        static string Words(int length)
        {
            var words = "the quick brown fox jumps over a lazy dog in Arlington tomorrow".Split(' ');
            return string.Join(' ', Enumerable.Range(0, length).Select(i => words[i % words.Length]))[..length].Trim();
        }

        static string Body(string part) => part[(part.IndexOf(") ", StringComparison.Ordinal) + 2)..];

        [Theory]
        [InlineData(170)]
        [InlineData(400)]
        [InlineData(1600)]
        [InlineData(2500)]
        public void Gsm7TextSplitsIntoNumberedSingleSegmentPartsThatReassemble(int length)
        {
            var text = Words(length);
            Assert.True(NonMmsFallback.IsGsm7(text));

            var parts = NonMmsFallback.SplitIntoSmsParts(text);

            Assert.True(parts.Length > 1);
            Assert.All(parts, part => Assert.True(NonMmsFallback.SmsLength(part, true) <= 160, $"{part.Length}: {part}"));
            Assert.All(parts.Select((part, i) => (part, i)), x => Assert.StartsWith($"({x.i + 1}/{parts.Length}) ", x.part));
            Assert.Equal(string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)), string.Join(' ', parts.Select(Body)));
        }

        [Fact]
        public void FourHundredGsm7CharactersIsThreeParts()
        {
            Assert.Equal(3, NonMmsFallback.SplitIntoSmsParts(Words(400)).Length);
        }

        [Fact]
        public void TextThatFitsOneSegmentIsNotSplitOrNumbered()
        {
            var gsm = new string('y', 160);
            Assert.Equal(new[] { gsm }, NonMmsFallback.SplitIntoSmsParts(gsm));

            var ucs2 = new string('y', 68) + "😀";
            Assert.Equal(new[] { ucs2 }, NonMmsFallback.SplitIntoSmsParts(ucs2));
        }

        [Fact]
        public void Gsm7ExtendedCharactersCountAsTwoSeptets()
        {
            Assert.Equal(2, NonMmsFallback.SmsLength("€", true));
            Assert.Equal(4, NonMmsFallback.SmsLength("a{b", true));

            // 100 euro signs are 200 septets: too long for one SMS, though only 100 characters.
            var text = new string('€', 100);
            Assert.True(NonMmsFallback.IsGsm7(text));
            var parts = NonMmsFallback.SplitIntoSmsParts(text);
            Assert.Equal(2, parts.Length);
            Assert.All(parts, part => Assert.True(NonMmsFallback.SmsLength(part, true) <= 160));
            Assert.Equal(text, string.Concat(parts.Select(Body)));
        }

        [Fact]
        public void Ucs2TextUsesSeventyCodeUnitParts()
        {
            var text = "Café ‘quoted’ reply 😀 " + Words(300);
            Assert.False(NonMmsFallback.IsGsm7(text));

            var parts = NonMmsFallback.SplitIntoSmsParts(text);

            Assert.True(parts.Length >= 5);
            Assert.All(parts, part => Assert.True(part.Length <= 70, $"{part.Length}: {part}"));
            Assert.Equal(string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)), string.Join(' ', parts.Select(Body)));
        }

        [Fact]
        public void TextWithoutSpacesIsCutWithoutBreakingSurrogatePairs()
        {
            var text = new string('a', 63) + "😀" + new string('b', 200);

            var parts = NonMmsFallback.SplitIntoSmsParts(text);

            Assert.All(parts, part => Assert.True(part.Length <= 70));
            Assert.All(parts, part => Assert.False(char.IsHighSurrogate(part[^1])));
            Assert.All(parts, part => Assert.False(char.IsLowSurrogate(Body(part)[0])));
            Assert.Equal(text, string.Concat(parts.Select(Body)));
        }

        [Fact]
        public void PrefixWidensWhenThereAreTenOrMoreParts()
        {
            var parts = NonMmsFallback.SplitIntoSmsParts(Words(1600));
            Assert.True(parts.Length >= 10);
            Assert.StartsWith($"(1/{parts.Length}) ", parts[0]);
            Assert.StartsWith($"({parts.Length}/{parts.Length}) ", parts[^1]);
            Assert.All(parts, part => Assert.True(part.Length <= 160));
        }
    }

    public class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // The dip cache and the clock are static, so these run one at a time.
    [CollectionDefinition("NonMmsFallbackState", DisableParallelization = true)]
    public class NonMmsFallbackState { }

    [Collection("NonMmsFallbackState")]
    public class NonMmsFallbackDecision
    {
        static readonly LrnInfo GoogleVoice = new("979E", "078F", "BANDWIDTH.COM CLEC, LLC - CO", "17202954975");
        static readonly LrnInfo Verizon = new("6006", "6006", "CELLCO PARTNERSHIP DBA VERIZON WIRELESS", "12065550000");

        public NonMmsFallbackDecision()
        {
            NonMmsFallback.ClearCache();
            NonMmsFallback.Clock = TimeProvider.System;
        }

        static Func<string, CancellationToken, Task<LrnInfo?>> Dip(LrnInfo? answer, List<string> calls) =>
            (number, _) => { calls.Add(number); return Task.FromResult(answer); };

        [Theory]
        [InlineData(null, NonMmsFallbackMode.Off)]
        [InlineData("", NonMmsFallbackMode.Off)]
        [InlineData("junk", NonMmsFallbackMode.Off)]
        [InlineData("7", NonMmsFallbackMode.Off)]
        [InlineData("on", NonMmsFallbackMode.On)]
        [InlineData(" On ", NonMmsFallbackMode.On)]
        [InlineData("dryrun", NonMmsFallbackMode.DryRun)]
        [InlineData("Off", NonMmsFallbackMode.Off)]
        public void ParsesTheMode(string? value, NonMmsFallbackMode expected) => Assert.Equal(expected, NonMmsFallback.ParseMode(value));

        [Fact]
        public void RecognisesBandwidthBySpidOrLec()
        {
            Assert.True(NonMmsFallback.IsBandwidth(GoogleVoice));
            Assert.True(NonMmsFallback.IsBandwidth(new LrnInfo("", "", "BANDWIDTH.COM CLEC, LLC - OR", "")));
            Assert.True(NonMmsFallback.IsBandwidth(new LrnInfo("979e", "", "", "")));
            Assert.False(NonMmsFallback.IsBandwidth(Verizon));
            Assert.False(NonMmsFallback.IsBandwidth(null));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(-56)]
        public async Task OtherRejectionsAreUntouchedAndNeverDip(int subcode)
        {
            var calls = new List<string>();
            var (outcome, _) = await NonMmsFallback.DecideAsync(subcode, "19703878324", false, NonMmsFallbackMode.On, Dip(GoogleVoice, calls));
            Assert.Equal(NonMmsFallbackOutcome.NotApplicable, outcome);
            Assert.Empty(calls);
        }

        [Fact]
        public async Task OffNeverDips()
        {
            var calls = new List<string>();
            var (outcome, _) = await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.Off, Dip(GoogleVoice, calls));
            Assert.Equal(NonMmsFallbackOutcome.Disabled, outcome);
            Assert.Empty(calls);
        }

        [Fact]
        public async Task GroupMessagesAndMediaAreUntouched()
        {
            var calls = new List<string>();
            Assert.Equal(NonMmsFallbackOutcome.GroupMessage,
                (await NonMmsFallback.DecideAsync(-57, "19703878324,12065550000", false, NonMmsFallbackMode.On, Dip(GoogleVoice, calls))).Outcome);
            Assert.Equal(NonMmsFallbackOutcome.HasMedia,
                (await NonMmsFallback.DecideAsync(-57, "19703878324", true, NonMmsFallbackMode.On, Dip(GoogleVoice, calls))).Outcome);
            Assert.Empty(calls);
        }

        [Fact]
        public async Task OnlyBandwidthRecipientsFallBack()
        {
            var calls = new List<string>();
            Assert.Equal(NonMmsFallbackOutcome.NotBandwidth,
                (await NonMmsFallback.DecideAsync(-57, "12065550000", false, NonMmsFallbackMode.On, Dip(Verizon, calls))).Outcome);
            Assert.Equal(NonMmsFallbackOutcome.SendAsSms,
                (await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.On, Dip(GoogleVoice, calls))).Outcome);
            Assert.Equal(NonMmsFallbackOutcome.DryRun,
                (await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.DryRun, Dip(GoogleVoice, calls))).Outcome);
            // The dip gets the 10 digit number, and the second ask for the same number came from the cache.
            Assert.Equal(new[] { "2065550000", "9703878324" }, calls);
        }

        [Fact]
        public async Task NoDipMeansNoFallback()
        {
            Assert.Equal(NonMmsFallbackOutcome.DipUnavailable,
                (await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.On, null)).Outcome);
            Assert.Equal(NonMmsFallbackOutcome.DipUnavailable,
                (await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.On, (_, _) => throw new HttpRequestException("boom"))).Outcome);
            Assert.Equal(NonMmsFallbackOutcome.DipUnavailable,
                (await NonMmsFallback.DecideAsync(-57, "19713794838", false, NonMmsFallbackMode.On, (_, _) => Task.FromResult<LrnInfo?>(new LrnInfo("", "", "", "")))).Outcome);
        }

        [Fact]
        public async Task DipCacheKeepsAnswersForSevenDaysAndFailuresForFiveMinutes()
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
            NonMmsFallback.Clock = clock;
            var calls = new List<string>();
            LrnInfo? answer = null;
            Func<string, CancellationToken, Task<LrnInfo?>> dip = (n, _) => { calls.Add(n); return Task.FromResult(answer); };

            Assert.Null(await NonMmsFallback.DipWithCacheAsync("19703878324", dip));
            answer = GoogleVoice;
            Assert.Null(await NonMmsFallback.DipWithCacheAsync("+1 (970) 387-8324", dip));
            Assert.Single(calls);

            clock.Now += TimeSpan.FromMinutes(6);
            Assert.Equal(GoogleVoice, await NonMmsFallback.DipWithCacheAsync("19703878324", dip));
            Assert.Equal(2, calls.Count);

            clock.Now += TimeSpan.FromDays(6);
            Assert.Equal(GoogleVoice, await NonMmsFallback.DipWithCacheAsync("9703878324", dip));
            Assert.Equal(2, calls.Count);

            clock.Now += TimeSpan.FromDays(2);
            Assert.Equal(GoogleVoice, await NonMmsFallback.DipWithCacheAsync("9703878324", dip));
            Assert.Equal(3, calls.Count);
        }
    }

    /// <summary>
    /// /message/send end to end, with FirstPoint and the LRN service faked.
    /// </summary>
    [Collection("NonMmsFallbackState")]
    public class NonMmsFallbackSend : IDisposable
    {
        const string SmsUrl = "https://sms.example.test/v1/retailsendmessage";
        const string MmsUrl = "https://mms.example.test/MMS_Send";
        // Flurl lowercases the host, and ForCallsTo patterns are case sensitive.
        const string LrnUrl = "https://lrn.bulkcnam.com/*";
        const string Ok = """{"response":{"code":0,"developertext":"","dlrid":"1","subcode":0,"text":"OK"}}""";
        const string MmsOk = """{"0":{"code":0,"subcode":0,"text":"OK","developertext":"","dlrid":"1"}}""";
        const string Mms57 = """{"0": {"code": 404, "subcode": -57, "text": "No route: Destination not MMS enabled", "developertext": "Generic Error", "dlrid": "1"}}""";
        const string LrnBandwidth = """{"tn":"19703878324","lrn":"17202954975","ocn":"078F","lata":"656","city":"DENVER","ratecenter":"DENVER","province":"CO","jurisdiction":"INDETERMINATE","local":"INDETERMINATE","lec":"BANDWIDTH.COM CLEC, LLC - CO","lectype":"CLEC","spid":"979E","activation":"1317008450"}""";
        const string LrnVerizon = """{"tn":"12065550000","lrn":"12065550000","ocn":"6006","lata":"674","city":"SEATTLE","ratecenter":"SEATTLE","province":"WA","jurisdiction":"INDETERMINATE","local":"INDETERMINATE","lec":"CELLCO PARTNERSHIP DBA VERIZON WIRELESS - WA","lectype":"WIRELESS","spid":"6006","activation":"1317008450"}""";

        class TestContext(DbContextOptions<MessagingContext> options) : MessagingContext(options)
        {
            // The real context always points at the user's Messaging.db; keep tests on the in-memory connection.
            protected override void OnConfiguring(DbContextOptionsBuilder options) { }
        }

        readonly SqliteConnection _connection = new("Data Source=:memory:");
        readonly MessagingContext _db;
        readonly HttpTest _http = new();

        public NonMmsFallbackSend()
        {
            NonMmsFallback.ClearCache();
            NonMmsFallback.Clock = TimeProvider.System;
            _connection.Open();
            _db = new TestContext(new DbContextOptionsBuilder<MessagingContext>().UseSqlite(_connection).Options);
            _db.Database.EnsureCreated();
        }

        public void Dispose()
        {
            _http.Dispose();
            _db.Dispose();
            _connection.Dispose();
            GC.SuppressFinalize(this);
        }

        static AppSettings Settings(string mode = "On", string key = "test-key") => new()
        {
            ConnectionStrings = new AppSettings.Connectionstrings
            {
                PComNetUsername = "u",
                PComNetPassword = "p",
                FirstPointOutboundMessageURL = SmsUrl,
                FirstPointOutboundMMSMessageURL = MmsUrl,
                BulkVSAPIKEY = key,
                NonMmsFallback = mode,
            }
        };

        static SendMessageRequest Request(string to, int length) => new()
        {
            MSISDN = "17206169975",
            To = to,
            Message = string.Join(' ', Enumerable.Repeat("word", length))[..length],
        };

        int Calls(string url) => _http.CallLog.Count(c => c.Request.Url.ToString().StartsWith(url.TrimEnd('*'), StringComparison.OrdinalIgnoreCase));

        [Fact]
        public async Task ShortSmsIsUnchanged()
        {
            _http.ForCallsTo(SmsUrl).RespondWith(Ok);

            var result = await Endpoints.SendMessageAsync(Request("19703878324", 100), null, Settings(), _db);

            var ok = Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal("SMS Message sent to 19703878324", ok.Value!.Message);
            Assert.Equal(1, Calls(SmsUrl));
            Assert.Equal(0, Calls(MmsUrl));
            Assert.Equal(0, Calls(LrnUrl));
        }

        [Fact]
        public async Task ShortGroupTextGoesOutAsOneMmsToEveryRecipient()
        {
            // FirstPoint's SMS endpoint answers OK to a recipient list but delivers to nobody, so a group text must use
            // the MMS endpoint even when it would fit in one SMS.
            _http.ForCallsTo(MmsUrl).RespondWith(MmsOk);

            var result = await Endpoints.SendMessageAsync(Request("12065550000,19703878324", 20), null, Settings(), _db);

            var ok = Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal("MMS Message sent to 12065550000,19703878324", ok.Value!.Message);
            Assert.Equal(1, Calls(MmsUrl));
            Assert.Equal(0, Calls(SmsUrl));
            var row = await _db.Messages.SingleAsync();
            Assert.Equal(MessageType.MMS, row.MessageType);
            Assert.Equal(20, row.Content.Length);
        }

        [Fact]
        public async Task GroupThatIncludesTheSenderIsStillAGroup()
        {
            // The sender is dropped from the list; two recipients remain, so it is still one group MMS.
            _http.ForCallsTo(MmsUrl).RespondWith(MmsOk);

            var result = await Endpoints.SendMessageAsync(Request("17206169975,12065550000,19703878324", 20), null, Settings(), _db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal(1, Calls(MmsUrl));
            Assert.Equal(0, Calls(SmsUrl));
        }

        [Fact]
        public async Task LongTextToAnMmsCapableRecipientStaysOneMms()
        {
            _http.ForCallsTo(MmsUrl).RespondWith(MmsOk);

            var result = await Endpoints.SendMessageAsync(Request("12065550000", 400), null, Settings(), _db);

            var ok = Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal("MMS Message sent to 12065550000", ok.Value!.Message);
            Assert.Equal(1, Calls(MmsUrl));
            Assert.Equal(0, Calls(SmsUrl));
            Assert.Equal(0, Calls(LrnUrl));
            // The MMS history row now keeps the text.
            Assert.Equal(400, (await _db.Messages.SingleAsync()).Content.Length);
        }

        [Fact]
        public async Task LongTextToANonMmsBandwidthNumberGoesOutAsNumberedSms()
        {
            _http.ForCallsTo(MmsUrl).RespondWith(Mms57);
            _http.ForCallsTo(LrnUrl).RespondWith(LrnBandwidth);
            _http.ForCallsTo(SmsUrl).RespondWith(Ok);

            var result = await Endpoints.SendMessageAsync(Request("19703878324", 400), null, Settings(), _db);

            Assert.True(result.Result is Ok<SendMessageResponse>, (result.Result as BadRequest<SendMessageResponse>)?.Value?.Message + " calls: " + string.Join(" | ", _http.CallLog.Select(c => c.Request.Url.Host + " " + c.Response?.StatusCode)));
            var ok = (Ok<SendMessageResponse>)result.Result;
            Assert.True(ok.Value!.MessageSent);
            Assert.Equal("SMS Message sent to 19703878324 in 3 parts because it can't receive MMS.", ok.Value.Message);
            Assert.Equal(1, Calls(MmsUrl));
            Assert.Equal(1, Calls(LrnUrl));
            Assert.Equal(3, Calls(SmsUrl));

            var bodies = _http.CallLog.Where(c => c.Request.Url.ToString() == SmsUrl).Select(c => c.RequestBody).ToList();
            Assert.Contains("%281%2F3%29", bodies[0]);
            Assert.Contains("%283%2F3%29", bodies[2]);

            var rows = await _db.Messages.ToListAsync();
            Assert.Single(rows, r => r.MessageType == MessageType.MMS && !r.Succeeded);
            Assert.Equal(3, rows.Count(r => r.MessageType == MessageType.SMS && r.Succeeded));
            Assert.DoesNotContain(rows, r => r.RawRequest.Contains("\"password\":\"p\"", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ConcatenatedModeSendsOneLongSms()
        {
            _http.ForCallsTo(MmsUrl).RespondWith(Mms57);
            _http.ForCallsTo(LrnUrl).RespondWith(LrnBandwidth);
            _http.ForCallsTo(SmsUrl).RespondWith(Ok);
            var settings = Settings();
            settings.ConnectionStrings.LongSMSFallback = "Concatenated";

            var result = await Endpoints.SendMessageAsync(Request("19703878324", 400), null, settings, _db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Equal(1, Calls(SmsUrl));
        }

        [Fact]
        public async Task FailedPartStopsAndReports()
        {
            _http.ForCallsTo(MmsUrl).RespondWith(Mms57);
            _http.ForCallsTo(LrnUrl).RespondWith(LrnBandwidth);
            _http.ForCallsTo(SmsUrl).RespondWith(Ok).RespondWith("""{"response":{"code":500,"developertext":"","dlrid":"","subcode":-1,"text":"Error"}}""");

            var result = await Endpoints.SendMessageAsync(Request("19703878324", 400), null, Settings(), _db);

            var bad = Assert.IsType<BadRequest<SendMessageResponse>>(result.Result);
            Assert.Contains("failed at part 2 of 3", bad.Value!.Message);
            Assert.Equal(2, Calls(SmsUrl));
        }

        [Theory]
        [InlineData("On", LrnVerizon, "test-key")]
        [InlineData("Off", LrnBandwidth, "test-key")]
        [InlineData("DryRun", LrnBandwidth, "test-key")]
        [InlineData("On", LrnBandwidth, "")]
        public async Task OtherwiseTheMmsErrorIsReturnedAsBefore(string mode, string lrn, string key)
        {
            _http.ForCallsTo(MmsUrl).RespondWith(Mms57);
            _http.ForCallsTo(LrnUrl).RespondWith(lrn);

            var result = await Endpoints.SendMessageAsync(Request("19703878324", 400), null, Settings(mode, key), _db);

            var bad = Assert.IsType<BadRequest<SendMessageResponse>>(result.Result);
            Assert.StartsWith("Failed to submit the MMS message to FirstPoint.", bad.Value!.Message);
            Assert.Equal(0, Calls(SmsUrl));
        }

        [Fact]
        public async Task GroupMessagesAreNotSplit()
        {
            _http.ForCallsTo(MmsUrl).RespondWith(Mms57);
            _http.ForCallsTo(LrnUrl).RespondWith(LrnBandwidth);

            var result = await Endpoints.SendMessageAsync(Request("19703878324,12065550000", 400), null, Settings(), _db);

            Assert.IsType<BadRequest<SendMessageResponse>>(result.Result);
            Assert.Equal(0, Calls(SmsUrl));
            Assert.Equal(0, Calls(LrnUrl));
        }

        [Fact]
        public async Task DryRunRequestsNeverReachTheVendors()
        {
            var result = await Endpoints.SendMessageAsync(Request("19703878324", 400), true, Settings(), _db);

            Assert.IsType<Ok<SendMessageResponse>>(result.Result);
            Assert.Empty(_http.CallLog);
        }
    }
}
