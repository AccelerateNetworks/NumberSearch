using Microsoft.AspNetCore.Http.HttpResults;

namespace Messaging.Tests
{
    [Collection("NonMmsFallbackState")]
    public class CarrierLookupTests
    {
        public CarrierLookupTests()
        {
            NonMmsFallback.ClearCache();
            NonMmsFallback.Clock = TimeProvider.System;
            CarrierLookup.ResetBudget();
        }

        static LrnInfo Info(string spid, string lec = "") => new(spid, "", lec, "");

        [Theory]
        [InlineData("6214", "NEW CINGULAR WIRELESS PCS, LLC", "att")]
        [InlineData("6006", "CELLCO PARTNERSHIP DBA VERIZON WIRELESS - WA", "verizon")]
        [InlineData("6529", "T-MOBILE USA, INC.", "tmobile")]
        [InlineData("392a", "", "tmobile")]
        [InlineData("979E", "", "bandwidth")]
        [InlineData("", "BANDWIDTH.COM CLEC, LLC - CO", "bandwidth")]
        [InlineData("147L", "SOMEBODY ELSE", "other")]
        public void NamesTheHostNetwork(string spid, string lec, string expected) =>
            Assert.Equal(expected, CarrierLookup.Name(Info(spid, lec)));

        [Fact]
        public void UnknownWhenTheDipFailed() => Assert.Null(CarrierLookup.Name(null));

        [Fact]
        public async Task LooksUpEachNumberOnceAndAnswersByTheNumberAsSent()
        {
            var calls = new List<string>();
            Func<string, CancellationToken, Task<LrnInfo?>> dip = (n, _) =>
            {
                lock (calls) { calls.Add(n); }
                return Task.FromResult<LrnInfo?>(n.EndsWith('3') ? Info("6214") : null);
            };
            var request = new CarrierRequest { Numbers = ["12065550123", "2065550124", "55555", "nonsense", "12065550123"] };

            var first = Assert.IsType<Ok<Dictionary<string, string?>>>((await CarrierLookup.LookupAsync(request, dip, TestContext.Current.CancellationToken)).Result).Value!;
            await CarrierLookup.LookupAsync(request, dip, TestContext.Current.CancellationToken);

            Assert.Equal(4, first.Count);
            Assert.Equal("att", first["12065550123"]);
            Assert.Null(first["2065550124"]);
            Assert.Null(first["55555"]);
            Assert.Null(first["nonsense"]);
            Assert.Equal(["2065550123", "2065550124"], calls.Order());
        }

        static async Task<Dictionary<string, string?>> Ask(Func<string, CancellationToken, Task<LrnInfo?>> dip, params string[] numbers) =>
            Assert.IsType<Ok<Dictionary<string, string?>>>((await CarrierLookup.LookupAsync(new CarrierRequest { Numbers = numbers }, dip, TestContext.Current.CancellationToken)).Result).Value!;

        [Fact]
        public async Task OneDipForTheSameNumberWrittenDifferentlyOrAskedAtTheSameTime()
        {
            int calls = 0;
            var gate = new TaskCompletionSource();
            Func<string, CancellationToken, Task<LrnInfo?>> dip = async (_, _) => { Interlocked.Increment(ref calls); await gate.Task; return Info("6006"); };

            var first = Ask(dip, "12065550123", "2065550123", "+1 (206) 555-0123");
            var second = Ask(dip, "12065550123");
            gate.SetResult();

            Assert.All((await first).Values, x => Assert.Equal("verizon", x));
            Assert.Equal("verizon", (await second)["12065550123"]);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ASlowDipAnswersNullInTimeAndIsKeptForTheNextQuestion()
        {
            int calls = 0;
            var gate = new TaskCompletionSource();
            Func<string, CancellationToken, Task<LrnInfo?>> dip = async (n, _) => { Interlocked.Increment(ref calls); if (n.EndsWith('3')) { await gate.Task; } return Info("6529"); };

            var started = DateTime.UtcNow;
            var answer = await Ask(dip, "12065550123", "12065550124");
            Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 1.5, 2.9);
            Assert.Null(answer["12065550123"]);
            Assert.Equal("tmobile", answer["12065550124"]);

            // still running: no second dip
            using var gone = new CancellationTokenSource(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CarrierLookup.LookupAsync(new CarrierRequest { Numbers = ["12065550123"] }, dip, gone.Token));

            gate.SetResult();
            for (int i = 0; i < 100 && (await Ask(dip, "12065550123"))["12065550123"] is null; i++) { await Task.Delay(10, TestContext.Current.CancellationToken); }
            Assert.Equal("tmobile", (await Ask(dip, "12065550123"))["12065550123"]);
            Assert.Equal(2, calls);
        }

        [Theory]
        [InlineData("8005551234")]
        [InlineData("5005551234")]
        [InlineData("9005551234")]
        [InlineData("55555")]
        public async Task NoDipForNumbersWithoutAUsefulLrn(string number)
        {
            int calls = 0;
            Assert.Null((await Ask((_, _) => { calls++; return Task.FromResult<LrnInfo?>(Info("6214")); }, number))[number]);
            Assert.Equal(0, calls);
        }

        [Fact]
        public async Task StopsAtTheDailyBudgetButStillAnswersFromTheCache()
        {
            int calls = 0;
            Func<string, CancellationToken, Task<LrnInfo?>> dip = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult<LrnInfo?>(Info("6214")); };
            foreach (var chunk in Enumerable.Range(0, CarrierLookup.MaxDipsPerDay + 40).Select(i => $"1206{2000000 + i}").Chunk(20)) { await Ask(dip, chunk); }

            Assert.Equal(CarrierLookup.MaxDipsPerDay, calls);
            Assert.Equal("att", (await Ask(dip, "12062000000"))["12062000000"]);
            Assert.Null((await Ask(dip, "12065550199"))["12065550199"]);
        }

        [Fact]
        public async Task AFailedLookupHereDoesNotStopTheSmsFallback()
        {
            Assert.Null((await Ask((_, _) => throw new HttpRequestException("boom"), "19703878324"))["19703878324"]);
            var (outcome, _) = await NonMmsFallback.DecideAsync(-57, "19703878324", false, NonMmsFallbackMode.On, (_, _) => Task.FromResult<LrnInfo?>(Info("979E")), TestContext.Current.CancellationToken);
            Assert.Equal(NonMmsFallbackOutcome.SendAsSms, outcome);
        }

        [Fact]
        public async Task RefusesNoneAndTooMany()
        {
            foreach (var numbers in new[] { [], Enumerable.Range(0, 21).Select(i => $"120655501{i:00}").ToArray() })
            {
                Assert.IsType<BadRequest<string>>((await CarrierLookup.LookupAsync(new CarrierRequest { Numbers = numbers }, null, TestContext.Current.CancellationToken)).Result);
            }
        }

        [Fact]
        public async Task WithoutAKeyEverythingIsUnknown()
        {
            var answer = Assert.IsType<Ok<Dictionary<string, string?>>>((await CarrierLookup.LookupAsync(new CarrierRequest { Numbers = ["12065550123"] }, null, TestContext.Current.CancellationToken)).Result).Value!;
            Assert.Null(answer["12065550123"]);
        }
    }
}
