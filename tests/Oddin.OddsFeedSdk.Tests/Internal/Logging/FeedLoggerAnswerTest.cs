using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

public class FeedLoggerAnswerTest : IDisposable
{
    private const string Token = "dummy-secret-7Qx9";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ClientRecorder _client = new();
    private readonly TestClientFactory _clientFactory;
    private readonly FakeTimeProvider _clock = new(Start);

    public FeedLoggerAnswerTest() => _clientFactory = new TestClientFactory(_client);

    [Fact]
    public async Task ALongAnswerWithLineBreaksIsOneShortLineAndTheOriginalStays()
    {
        string response = "first line\r\n" + new string('a', 3000) + "\r\nlast line";
        var original = new CommunicationException(
            "the request failed", "https://api.example/v1/x", HttpStatusCode.BadRequest, response, null);
        string originalText = original.ToString();
        string originalMessage = original.Message;

        ClientLine line = await LogAsync(original, "a failed call");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        string text = masked.ToString();
        Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", text, StringComparison.Ordinal);
        Assert.InRange(text.Length, 1, 2048);
        Assert.True(
            text.StartsWith("Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=", StringComparison.Ordinal),
            text);
        Assert.Equal(originalText, original.ToString());
        Assert.Equal(response, original.Response);
        Assert.Equal(originalMessage, original.Message);
    }

    [Fact]
    public async Task AShortAnswerWithOnlyALineBreakIsOneLineAndALongOneWithoutIsCut()
    {
        var shortOne = new CommunicationException(
            "failed", "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok\r\nfine", null);
        ClientLine shortLine = await LogAsync(shortOne, "short");
        var shortMasked = Assert.IsType<MaskedException>(shortLine.Exception);
        Assert.Equal(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=ok??fine",
            shortMasked.ToString());
        Assert.Null(shortMasked.InnerException);
        Assert.Equal("ok\r\nfine", shortOne.Response);

        string longResponse = new string('b', 3000);
        var longOne = new CommunicationException(
            "failed", "https://api.example/v1/x", HttpStatusCode.BadRequest, longResponse, null);
        ClientLine longLine = await LogAsync(longOne, "long");
        var longMasked = Assert.IsType<MaskedException>(longLine.Exception);
        string longText = longMasked.ToString();
        Assert.Equal(2048, longText.Length);
        Assert.Equal('…', longText[^1]);
        Assert.True(
            longText.StartsWith("Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=", StringComparison.Ordinal),
            longText);
        Assert.Null(longMasked.InnerException);
        Assert.Equal(longResponse, longOne.Response);
    }

    [Fact]
    public async Task TheApiMessageWithALineBreakIsShortenedInTheLoggedException()
    {
        var original = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "body\r\nline", null);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal("the API said:??bad request", masked.Message);
        Assert.Equal(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=body??line",
            masked.ToString());
        Assert.Equal("the API said:\r\nbad request", original.Message);
    }

    [Fact]
    public async Task AnItemNotFoundThatRepeatsTheAnswerKeepsItsOwnWordsAndShortensTheAnswer()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "body\r\nline", null);
        var original = new ItemNotFoundException("id-1", "item not found: " + comm.Message, comm);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal("item not found: the API said:??bad request", masked.Message);
        string text = masked.ToString();
        Assert.Contains(typeof(ItemNotFoundException).FullName!, text, StringComparison.Ordinal);
        Assert.Contains("item not found: the API said:??bad request", text, StringComparison.Ordinal);
        Assert.Contains(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=body??line",
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain("body\r\nline", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the API said:\r\nbad request", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandlerExceptionKeepsItsTypeMessageAndStackTraceAndShortensTheAnswer()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "body\r\nline", null);
        HandlerException thrown;
        try
        {
            throw new HandlerException("handler saw: " + Token + " " + comm.Message, comm);
        }
        catch (HandlerException caught)
        {
            thrown = caught;
        }

        string stackTrace = thrown.StackTrace!;
        ClientLine line = await LogAsync(thrown, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal("handler saw: <access token> the API said:??bad request", masked.Message);
        Assert.Equal(stackTrace, masked.StackTrace);
        string text = masked.ToString();
        Assert.Contains(typeof(HandlerException).FullName!, text, StringComparison.Ordinal);
        Assert.Contains("handler saw: <access token> the API said:??bad request", text, StringComparison.Ordinal);
        Assert.Contains(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=body??line",
            text,
            StringComparison.Ordinal);
        Assert.Contains(stackTrace, text, StringComparison.Ordinal);
        Assert.DoesNotContain("body\r\nline", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the API said:\r\nbad request", text, StringComparison.Ordinal);
        Assert.Empty(TokenForms.In(text, Token));
        Assert.Empty(TokenForms.In(masked.Message, Token));
    }

    [Fact]
    public async Task AnAggregateExceptionKeepsItsOwnWordsAndShortensTheAnswer()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "body\r\nline", null);
        var original = new AggregateException("aggregate: " + comm.Message, comm);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal(
            "aggregate: the API said:??bad request (the API said:??bad request)",
            masked.Message);
        string text = masked.ToString();
        Assert.Contains(typeof(AggregateException).FullName!, text, StringComparison.Ordinal);
        Assert.Contains("aggregate: the API said:??bad request", text, StringComparison.Ordinal);
        Assert.Contains(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=body??line",
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain("body\r\nline", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the API said:\r\nbad request", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInnerExceptionOfACommunicationExceptionDoesNotReachTheLogger()
    {
        var inner = new InvalidOperationException("inner\r\nline");
        var original = new CommunicationException(
            "outer", "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok", inner);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal("outer", masked.Message);
        Assert.Equal("Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=ok", masked.ToString());
        Assert.DoesNotContain("inner", masked.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTokenAcrossTheCutIsMaskedBeforeTheCut()
    {
        const string prefix = "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=";
        int start = 2048 - 5;
        string response = new string('a', start - prefix.Length) + Token + new string('b', 100);
        var original = new CommunicationException(
            "failed", "https://api.example/v1/x", HttpStatusCode.BadRequest, response, null);
        string raw = original.ToString();
        int at = raw.IndexOf(Token, StringComparison.Ordinal);
        Assert.InRange(at, 0, 2047);
        Assert.True(at + Token.Length > 2048);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        string text = masked.ToString();
        Assert.Empty(TokenForms.In(text, Token));
        Assert.DoesNotContain(TokenForms.Prefix, text, StringComparison.Ordinal);
        for (int i = 0; i + 4 <= Token.Length; i++)
        {
            Assert.DoesNotContain(Token.Substring(i, 4), text, StringComparison.Ordinal);
        }

        Assert.InRange(text.Length, 1, 2048);
        Assert.True(text.StartsWith(prefix, StringComparison.Ordinal), text);
    }

    [Fact]
    public async Task TheLongestChangedPieceIsReplacedFirst()
    {
        string innerMessage = new string('x', 2049);
        var inner = new InvalidOperationException(innerMessage);
        string response = innerMessage + new string('y', 100);
        var original = new CommunicationException(
            "failed", "https://api.example/v1/x", HttpStatusCode.BadRequest, response, inner);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        string text = masked.ToString();
        Assert.InRange(text.Length, 1, 2048);
        Assert.True(
            text.StartsWith("Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=", StringComparison.Ordinal),
            text);
        Assert.Equal('…', text[^1]);
    }

    [Fact]
    public async Task TheStackTraceOfTheOuterExceptionIsMasked()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok", null);
        var original = new StackedException("outer", comm, "trace " + Token);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Equal("outer", masked.Message);
        Assert.Equal("trace <access token>", masked.StackTrace);
        Assert.Empty(TokenForms.In(masked.ToString(), Token));
        Assert.DoesNotContain("the API said:\r\nbad request", masked.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOuterExceptionThatThrowsWhenAskedIsReplacedByItsTypeName()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok", null);
        var original = new ThrowingWrapperException(comm);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Equal(typeof(ThrowingWrapperException).FullName, masked.Message);
        Assert.Equal(typeof(ThrowingWrapperException).FullName, masked.ToString());
        Assert.Null(masked.StackTrace);
        Assert.Null(masked.InnerException);
    }

    [Fact]
    public async Task AnInnerExceptionThatThrowsWhenAskedIsReplacedByItsTypeName()
    {
        var original = new CommunicationException(
            "outer", "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok", new ThrowingMessageException());

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Equal(typeof(ThrowingMessageException).FullName, masked.Message);
        Assert.Equal(typeof(ThrowingMessageException).FullName, masked.ToString());
        Assert.Null(masked.StackTrace);
        Assert.Null(masked.InnerException);
    }

    [Fact]
    public async Task AnExceptionWithoutAChangedPieceIsTheSameInstance()
    {
        var shortAnswer = new CommunicationException(
            "ok", "https://api.example/v1/x", HttpStatusCode.OK, "fine", null);
        ClientLine shortLine = await LogAsync(shortAnswer, "ok");
        Assert.Same(shortAnswer, shortLine.Exception);

        var multiLine = new InvalidOperationException("first line\nsecond line");
        ClientLine multiLineLine = await LogAsync(multiLine, "failed");
        Assert.Same(multiLine, multiLineLine.Exception);
    }

    [Fact]
    public async Task AnExceptionValueOfALineIsShortenedToo()
    {
        var original = new CommunicationException(
            "the API said:\r\nbad request", "https://api.example/v1/x", HttpStatusCode.BadRequest, "body\r\nline", null);
        var state = new[]
        {
            new KeyValuePair<string, object?>("Error", original),
            new KeyValuePair<string, object?>("{OriginalFormat}", "failed {Error}")
        };

        ClientLine line = await LogValuesAsync(null, state, "failed {Error}");

        Assert.Null(line.Exception);
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        var masked = Assert.IsType<MaskedException>(received[0].Value);
        Assert.Null(masked.InnerException);
        Assert.Equal("the API said:??bad request", masked.Message);
        Assert.Equal(
            "Url=https://api.example/v1/x|ResponseCode=BadRequest|Response=body??line",
            masked.ToString());
        Assert.Equal("the API said:\r\nbad request", original.Message);
    }

    [Fact]
    public async Task TextValuesAndTheLineTextAreKeptOnOneLineWithoutChangingTheirLength()
    {
        const string breaks = "a\nb\rc\u2028d";
        const string clean = "nothing to replace";
        string longText = new string('x', 10_001);
        var state = new[]
        {
            new KeyValuePair<string, object?>("What", breaks),
            new KeyValuePair<string, object?>("Long", longText),
            new KeyValuePair<string, object?>("Count", 42),
            new KeyValuePair<string, object?>("Clean", clean),
            new KeyValuePair<string, object?>("{OriginalFormat}", "line\nbreak\rhere\u2028end")
        };

        ClientLine line = await LogValuesAsync(null, state, "line\nbreak\rhere\u2028end");

        Assert.Equal("line?break?here?end", line.Text);
        Assert.Equal("line?break?here?end", line.StateText);
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        Assert.Equal("a?b?c?d", received[0].Value);
        Assert.Equal(7, ((string)received[0].Value!).Length);
        Assert.Equal(longText, received[1].Value);
        Assert.Equal(10_001, ((string)received[1].Value!).Length);
        Assert.Equal(42, received[2].Value);
        Assert.Same(clean, received[3].Value);
        Assert.Equal("line?break?here?end", received[4].Value);
    }

    [Fact]
    public async Task ATextWithNothingToReplaceStaysTheSameInstance()
    {
        const string clean = "nothing to replace";

        ClientLine line = await LogAsync(null, clean);

        Assert.Same(clean, line.Text);
        Assert.Same(clean, line.StateText);
    }

    [Fact]
    public async Task AReasonAfterAnAddressOf512CharactersSurvives()
    {
        const string addressStart = "https://api.example/v1/";
        string address = addressStart + new string('a', 512 - addressStart.Length);
        Assert.Equal(512, address.Length);
        string message = "Failed to get data: GET " + address + ": answered 404, reason: no such match\r\n";
        var original = new CommunicationException(
            message, address, HttpStatusCode.NotFound, "not found", null);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Contains(address, masked.Message, StringComparison.Ordinal);
        Assert.Contains("answered 404, reason: no such match??", masked.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", masked.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", masked.Message, StringComparison.Ordinal);
        Assert.Equal(message, original.Message);
    }

    [Fact]
    public async Task AnExceptionThatThrowsWhenAskedIsReplacedByItsTypeName()
    {
        ClientLine messageLine = await LogAsync(new ThrowingMessageCommunicationException(), "failed");
        var fromMessage = Assert.IsType<MaskedException>(messageLine.Exception);
        Assert.Equal(typeof(ThrowingMessageCommunicationException).FullName, fromMessage.Message);
        Assert.Equal(typeof(ThrowingMessageCommunicationException).FullName, fromMessage.ToString());
        Assert.Null(fromMessage.StackTrace);
        Assert.Null(fromMessage.InnerException);

        ClientLine textLine = await LogAsync(new ThrowingTextCommunicationException(), "failed");
        var fromText = Assert.IsType<MaskedException>(textLine.Exception);
        Assert.Equal(typeof(ThrowingTextCommunicationException).FullName, fromText.Message);
        Assert.Equal(typeof(ThrowingTextCommunicationException).FullName, fromText.ToString());
        Assert.Null(fromText.StackTrace);
        Assert.Null(fromText.InnerException);
    }

    [Fact]
    public async Task TheCredentialsCheckFailedLineThroughTheRealLogMethodIsOneShortLine()
    {
        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(Token), _clock);
        try
        {
            ILogger logger = factory.CreateLogger("test");
            var log = new RecoveryActorLog(logger);
            var original = new CommunicationException(
                "the API said:\r\nbad request",
                "https://api.example/v1/x",
                HttpStatusCode.Unauthorized,
                "body\r\nline",
                null);
            log.CredentialsCheckFailed(original);

            ClientLine line = await _client.NextAsync("the credentials line");

            Assert.Equal(LogLevel.Debug, line.Level);
            Assert.Equal("The check of the credentials failed", line.Text);
            var masked = Assert.IsType<MaskedException>(line.Exception);
            Assert.Null(masked.InnerException);
            string text = masked.ToString();
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", text, StringComparison.Ordinal);
            Assert.InRange(text.Length, 1, 2048);
            Assert.True(
                text.StartsWith(
                    "Url=https://api.example/v1/x|ResponseCode=Unauthorized|Response=",
                    StringComparison.Ordinal),
                text);
            Assert.Equal("the API said:\r\nbad request", original.Message);
        }
        finally
        {
            await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        }
    }

    [Fact]
    public async Task AnAnswerInALaterChildOfAnAggregateIsShortenedToo()
    {
        var comm = new CommunicationException(
            "the API said:\r\nbad request",
            "https://api.example/v1/x",
            HttpStatusCode.BadRequest,
            "body\r\n" + new string('a', 3000),
            null);
        var original = new AggregateException("aggregate", new InvalidOperationException("clean"), comm);
        Assert.NotSame(comm, original.InnerException);

        ClientLine line = await LogAsync(original, "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Null(masked.InnerException);
        Assert.Equal("aggregate (clean) (the API said:??bad request)", masked.Message);
        string text = masked.ToString();
        Assert.Contains("|Response=body??aaa", text, StringComparison.Ordinal);
        Assert.DoesNotContain("body\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the API said:\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 2048), text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongMessageOfTheApiIsCutAlsoInsideAWrapper()
    {
        string message = new string('m', 3000);
        string expected = new string('m', 2047) + "…";
        var comm = new CommunicationException(
            message, "https://api.example/v1/x", HttpStatusCode.BadRequest, "ok", null);

        ClientLine direct = await LogAsync(comm, "failed");
        ClientLine wrapped = await LogAsync(
            new ItemNotFoundException("id-1", "item not found: " + message, comm), "failed");

        Assert.Equal(expected, Assert.IsType<MaskedException>(direct.Exception).Message);
        Assert.Equal("item not found: " + expected, Assert.IsType<MaskedException>(wrapped.Exception).Message);
        Assert.Equal(message, comm.Message);
    }

    [Fact]
    public async Task ALongPieceThatHoldsAShorterOneFoundBeforeItIsCut()
    {
        const string shorter = "a\nb";
        string longer = shorter + new string('x', 3000);
        var comm = new CommunicationException(
            "failed",
            "https://api.example/v1/x",
            HttpStatusCode.BadRequest,
            "ok",
            new InvalidOperationException(shorter, new InvalidOperationException(longer)));

        ClientLine line = await LogAsync(new HandlerException("saw " + shorter + " and " + longer, comm), "failed");

        var masked = Assert.IsType<MaskedException>(line.Exception);
        Assert.Equal("saw a?b and a?b" + new string('x', 2044) + "…", masked.Message);
    }

    [Fact]
    public async Task ALongLineWithABreakKeepsItsEnd()
    {
        string text = "line\n" + new string('x', 10_000) + " answered 200";

        ClientLine line = await LogAsync(null, text);

        Assert.Equal(text.Replace('\n', '?'), line.Text);
        Assert.Equal(line.Text, line.StateText);
    }

    public void Dispose()
    {
        _clientFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<ClientLine> LogAsync(Exception? exception, string text)
    {
        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(Token), _clock);
        try
        {
            ILogger logger = factory.CreateLogger("test");
            logger.Log(LogLevel.Warning, new EventId(1), text, exception, static (state, _) => state);
            return await _client.NextAsync("the line");
        }
        finally
        {
            await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        }
    }

    private async Task<ClientLine> LogValuesAsync(
        Exception? exception,
        KeyValuePair<string, object?>[] state,
        string text)
    {
        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(Token), _clock);
        try
        {
            ILogger logger = factory.CreateLogger("test");
            logger.Log(LogLevel.Warning, new EventId(1), state, exception, (_, _) => text);
            return await _client.NextAsync("the line");
        }
        finally
        {
            await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        }
    }

    private sealed class HandlerException : Exception
    {
        internal HandlerException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    private sealed class ThrowingMessageCommunicationException : CommunicationException
    {
        internal ThrowingMessageCommunicationException()
            : base("clean")
        {
        }

        public override string Message => throw new InvalidOperationException("no");
    }

    private sealed class ThrowingTextCommunicationException : CommunicationException
    {
        internal ThrowingTextCommunicationException()
            : base("clean")
        {
        }

        public override string ToString() => throw new InvalidOperationException("no");
    }

    private sealed class ThrowingMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("no");
    }

    private sealed class ThrowingWrapperException : Exception
    {
        internal ThrowingWrapperException(Exception inner)
            : base("outer", inner)
        {
        }

        public override string Message => throw new InvalidOperationException("no");
    }

    private sealed class StackedException : Exception
    {
        private readonly string _stackTrace;

        internal StackedException(string message, Exception inner, string stackTrace)
            : base(message, inner) => _stackTrace = stackTrace;

        public override string? StackTrace => _stackTrace;
    }
}
