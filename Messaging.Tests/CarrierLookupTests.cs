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
