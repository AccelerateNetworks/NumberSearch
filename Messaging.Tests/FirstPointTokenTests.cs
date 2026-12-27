using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using Models;

namespace Messaging.Tests
{
    /// <summary>
    /// The token FirstPoint puts in its inbound callback URLs, including the rotation window where two tokens are
    /// accepted. No database or network. Run with: dotnet test --filter FullyQualifiedName~FirstPointTokenTests
    /// </summary>
    public class FirstPointTokenTests
    {
        private const string Current = "current-test-token";
        private const string Next = "next-test-token";

        private static AppSettings Settings(string current, string next) => new()
        {
            ConnectionStrings = new() { PComNetIncomingToken = current, PComNetIncomingTokenNext = next }
        };

        [Theory]
        [InlineData(Current, true)]
        [InlineData(Next, false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("made-up-token", false)]
        [InlineData("current-test-toke", false)]
        public void OnlyTheCurrentTokenWorksWithoutANextToken(string? token, bool accepted)
        {
            Assert.Equal(accepted, Endpoints.IsFirstPointIncomingToken(token, Settings(Current, string.Empty), "SMS"));
        }

        [Theory]
        [InlineData(Current, true)]
        [InlineData(Next, true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("made-up-token", false)]
        public void BothTokensWorkDuringARotation(string? token, bool accepted)
        {
            Assert.Equal(accepted, Endpoints.IsFirstPointIncomingToken(token, Settings(Current, Next), "MMS"));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("anything")]
        public void BlankSettingsNeverMatch(string? token)
        {
            Assert.False(Endpoints.IsFirstPointIncomingToken(token, Settings(string.Empty, string.Empty), "SMS"));
        }

        [Fact]
        public async Task InboundSmsWithABlankTokenIsRefusedWhenNoNextTokenIsSet()
        {
            var context = new DefaultHttpContext();
            var result = await Endpoints.InboundSMSFirstPointComAsync(context, string.Empty, Settings(Current, string.Empty), null!);
            Assert.IsType<UnauthorizedHttpResult>(result.Result);
        }

        [Fact]
        public async Task InboundSmsWithAnOldTokenIsRefusedAfterTheRotation()
        {
            var context = new DefaultHttpContext();
            var result = await Endpoints.InboundSMSFirstPointComAsync(context, Current, Settings(Next, string.Empty), null!);
            Assert.IsType<UnauthorizedHttpResult>(result.Result);
        }
    }
}
