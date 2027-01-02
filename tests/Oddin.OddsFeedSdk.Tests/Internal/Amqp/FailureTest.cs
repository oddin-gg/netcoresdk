using System.Net.Sockets;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>What each failure counts as when reconnecting.</summary>
public class FailureTest
{
    private const int AccessRefused = 403;
    private const int NotAllowed = 530;
    private const int ConnectionForced = 320;
    private const int PreconditionFailed = 406;

    [Fact]
    public void ARefusedLoginOrVirtualHostIsARefusal()
    {
        Assert.Equal(
            Failure.Refused,
            Failures.Of(new IOException("outer", new AuthenticationFailureException("ACCESS_REFUSED"))));
        Assert.Equal(
            Failure.Refused,
            Failures.Of(Closed(AccessRefused, "ACCESS_REFUSED - Login was refused")));
        Assert.Equal(
            Failure.Refused,
            Failures.Of(Closed(NotAllowed, "NOT_ALLOWED - vhost /oddinfeed/9 not found")));
    }

    [Fact]
    public void ABrokerAtItsLimitIsOutOfResources()
    {
        Assert.Equal(
            Failure.Resources,
            Failures.Of(Closed(
                NotAllowed,
                "NOT_ALLOWED - access to vhost '/oddinfeed/53' refused for user 'token': connection limit (5) is reached")));
    }

    [Fact]
    public void ACloseDuringTheLoginIsARefusalOnlyWhenTheBrokerSaysSo()
    {
        // the client's "possible" refusal is any close during the login, a shutting-down broker included
        Assert.Equal(
            Failure.Network,
            Failures.Of(new PossibleAuthenticationFailureException(
                "possibly",
                Closed(ConnectionForced, "CONNECTION_FORCED - broker forced connection closure"))));
        Assert.Equal(
            Failure.Refused,
            Failures.Of(new PossibleAuthenticationFailureException(
                "possibly",
                Closed(AccessRefused, "ACCESS_REFUSED - Login was refused"))));
    }

    [Fact]
    public void AnythingElseIsTheNetwork()
    {
        Assert.Equal(
            Failure.Network,
            Failures.Of(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(
            Failure.Network,
            Failures.Of(Closed(ConnectionForced, "CONNECTION_FORCED")));
        Assert.Equal(Failure.Network, Failures.Of(null));
    }

    [Fact]
    public void TheDescriptionIsTheBrokersReasonWhenItGaveOne()
    {
        Assert.Equal(
            "403 ACCESS_REFUSED - Login was refused",
            Failures.Describe(
                new IOException("outer", Closed(AccessRefused, "ACCESS_REFUSED - Login was refused")),
                new TokenMask("a-token")));
        var refused = new SocketException((int)SocketError.ConnectionRefused);
        Assert.Equal(
            refused.Message,
            Failures.Describe(
                new IOException("outer", refused),
                new TokenMask("a-token")));
    }

    [Fact]
    public void TheAccessTokenTheBrokerQuotesIsTakenOut()
    {
        Exception refused = Thrown(new IOException(
            "outer",
            Closed(
                NotAllowed,
                "NOT_ALLOWED - access to vhost '/oddinfeed/53' refused for user 'secret-token': connection limit (5) is reached")));
        var mask = new TokenMask("secret-token");
        string described = Failures.Describe(refused, mask);
        Assert.DoesNotContain("secret-token", described);
        Assert.Contains("refused for user '<access token>'", described);
        Exception redacted = mask.Exception(refused) ?? refused;
        Assert.DoesNotContain("secret-token", redacted.Message);
        Assert.Equal(refused.StackTrace, redacted.StackTrace);
    }

    /// <summary>A percent-encoded token is taken out with the hex digits of its escapes in any case, mixed too.</summary>
    [Fact]
    public void AnEncodedTokenIsTakenOutWhateverTheCaseOfItsHexDigits()
    {
        Assert.Equal(
            "vhost '/x<access token>' and '/x<access token>' and '/x<access token>' for user '<access token>'",
            new TokenMask("/?").Text("vhost '/x%2f%3F' and '/x%2F%3f' and '/x%2f%3f' for user '/?'"));
        Assert.Equal("a<access token>b %ZZ%2", new TokenMask("/").Text("a%2fb %ZZ%2"));
    }

    /// <summary>
    /// A literal token that overlaps an escape of the text, or follows a <c>%</c> with letters a hex digit can be, is
    /// found as it is: only the hex digits of the token's own escapes are compared in any case, and what is replaced is
    /// the text's own span.
    /// </summary>
    [Theory]
    [InlineData("vhost /x%2fsecret", "fsecret", "vhost /x%2<access token>")]
    [InlineData("x%abcdef", "abcdef", "x%<access token>")]
    [InlineData("x%ABcdef", "ABcdef", "x%<access token>")]
    [InlineData("x%2fsecret", "2fsecret", "x%<access token>")]
    [InlineData("a%2f b", "2f", "a%<access token> b")]
    [InlineData("100%ab%2Fab", "ab", "100%<access token>%2F<access token>")]
    [InlineData("%2f%2fx and /x", "/x", "%2f<access token> and <access token>")]
    public void ALiteralTokenThatOverlapsAnEscapeOfTheTextIsTakenOut(string text, string token, string redacted)
    {
        var mask = new TokenMask(token);
        Assert.Equal(redacted, mask.Text(text));
        Assert.DoesNotContain(token, mask.Text(text));
    }

    /// <summary>
    /// The broker, and the client library with it, put the user in more places than the reply text: in
    /// a message of the exception that wraps it, in a cause, in an aggregate one, and in the forms of a
    /// quoted string or a URL. What the SDK hands on is a copy with one message and no cause, so no
    /// part of the original, the reason and the connection it refers to included, stays reachable, and
    /// none of those forms gets through.
    /// </summary>
    [Theory]
    [InlineData(TokenForms.Prefix)]
    [InlineData(TokenForms.Prefix + ".*+[](){}$^|")]
    [InlineData(TokenForms.Prefix + "\"\\'")]
    [InlineData(TokenForms.Prefix + "@+%/:")]
    public void TheTokenInAnyFormAndAnyPartOfAFailureIsNotInWhatTheSdkHandsOn(string token)
    {
        IReadOnlyList<string> forms = TokenForms.Of(token);
        var mask = new TokenMask(token);
        // once with each form alone, and once with all of them
        var texts = new List<string>(forms) { string.Join(" ", forms) };
        foreach (string text in texts)
        {
            var close = new ShutdownEventArgs(
                ShutdownInitiator.Peer,
                NotAllowed,
                "NOT_ALLOWED - access to vhost '/oddinfeed/53' refused for user '" + text + "' (" + text + ")");
            var channelClose = new ShutdownEventArgs(
                ShutdownInitiator.Peer,
                AccessRefused,
                "ACCESS_REFUSED - access to queue 'q' refused for user \"" + text + "\"");
            var wrapped = new IOException(
                "could not log in as " + text,
                new IOException(text, new IOException(text)));
            var failures = new List<Exception>
            {
                new AuthenticationFailureException("ACCESS_REFUSED - Login was refused for " + text),
                new PossibleAuthenticationFailureException(
                    "possibly",
                    new OperationInterruptedException(close)),
                new IOException("outer", new OperationInterruptedException(close)),
                new OperationInterruptedException(close),
                new OperationInterruptedException(channelClose),
                new IOException("outer", new OperationInterruptedException(channelClose)),
                wrapped,
                new IOException("outer", new IOException(text)),
                new InvalidOperationException(text),
                new AggregateException(new IOException(text))
            };
            foreach (Exception failure in failures)
            {
                Exception handedOn = mask.Exception(failure) ?? failure;
                string printed = handedOn.ToString();
                string asWhat = failure.GetType().Name + " with " + text;
                Assert.Empty(TokenForms.In(printed, token));
                Assert.Empty(TokenForms.In(Failures.Describe(failure, mask), token));
                Assert.Empty(TokenForms.In(mask.Text(text + " " + failure), token));
                Assert.Equal(new[] { handedOn }, TokenForms.Reachable(handedOn));
            }
        }
    }

    [Fact]
    public void AQueueLimitOnAChannelIsOutOfResources()
    {
        Assert.Equal(
            Failure.Resources,
            Failures.Of(new IOException(
                "outer",
                new OperationInterruptedException(new ShutdownEventArgs(
                    ShutdownInitiator.Peer,
                    PreconditionFailed,
                    "PRECONDITION_FAILED - cannot declare queue: queue limit in vhost '/oddinfeed/53' (10) is reached")))));
    }

    [Fact]
    public void ATokenWithLimitInItIsStillARefusal()
    {
        Exception refused = Closed(
            NotAllowed,
            "NOT_ALLOWED - access to vhost '/oddinfeed/53' refused for user 'unlimited-token'");
        Assert.Equal(Failure.Refused, Failures.Of(refused));
        Exception atTheLimit = Closed(
            NotAllowed,
            "NOT_ALLOWED - access to vhost '/oddinfeed/53' refused for user 'unlimited-token': connection limit (0) is reached");
        Assert.Equal(Failure.Resources, Failures.Of(atTheLimit));
    }

    [Fact]
    public void AChannelTheBrokerRefusesIsARefusal()
    {
        Exception refused = new IOException(
            "outer",
            new OperationInterruptedException(new ShutdownEventArgs(
                ShutdownInitiator.Peer,
                AccessRefused,
                "ACCESS_REFUSED - access to queue 'amq.gen-1' in vhost '/oddinfeed/53' refused for user 'secret-token'")));
        Assert.Equal(Failure.Refused, Failures.Of(refused));
        string described = Failures.Describe(refused, new TokenMask("secret-token"));
        Assert.StartsWith("403 ACCESS_REFUSED", described, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", described);
    }

    [Fact]
    public void ATimeoutIsTheLibrariesTimeoutOrTheConnectionStartNeverReceived()
    {
        Assert.True(Failures.IsTimeout(new TimeoutException("timed out"), CancellationToken.None));
        Assert.True(Failures.IsTimeout(
            new IOException("outer", new TimeoutException("timed out")),
            CancellationToken.None));
        Assert.True(Failures.IsTimeout(
            new IOException("connection.start was never received, likely due to a network timeout"),
            CancellationToken.None));
        Assert.False(Failures.IsTimeout(
            new IOException("the connection timed out"),
            CancellationToken.None));
        Assert.False(Failures.IsTimeout(
            new OperationCanceledException(),
            new CancellationToken(canceled: true)));
    }

    [Fact]
    public void AConnectionStartNeverReceivedWithAnInnerCauseIsNotATimeout()
    {
        var dropped = new IOException(
            "connection.start was never received, likely due to a network timeout",
            new EndOfStreamException("Pipe is completed."));
        Assert.False(Failures.IsTimeout(dropped, CancellationToken.None));
        Assert.False(Failures.IsTimeout(new BrokerUnreachableException(dropped), CancellationToken.None));
        Assert.True(Failures.IsTimeout(
            new IOException(
                "connection.start was never received, likely due to a network timeout",
                new TimeoutException("timed out")),
            CancellationToken.None));
    }

    [Fact]
    public void ASocketThatTimedOutIsATimeoutByItself()
    {
        var timedOut = new SocketException((int)SocketError.TimedOut);
        var neverReceived = new IOException(
            "connection.start was never received, likely due to a network timeout",
            timedOut);
        Assert.True(Failures.IsTimeout(timedOut, CancellationToken.None));
        Assert.True(Failures.IsTimeout(neverReceived, CancellationToken.None));
        Assert.True(Failures.IsTimeout(new BrokerUnreachableException(neverReceived), CancellationToken.None));
        Assert.True(Failures.IsTimeout(
            new AggregateException(
                new IOException("outer"),
                new IOException("connection.start was never received, likely due to a network timeout", timedOut)),
            CancellationToken.None));
        Assert.False(Failures.IsTimeout(
            new IOException(
                "connection.start was never received, likely due to a network timeout",
                new SocketException((int)SocketError.ConnectionReset)),
            CancellationToken.None));
        Assert.False(Failures.IsTimeout(
            new SocketException((int)SocketError.ConnectionRefused),
            CancellationToken.None));
    }

    [Fact]
    public void TheSettingsDoNotPrintTheToken()
    {
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-53-1",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(5),
            1 << 20,
            200,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));
        string text = settings.ToString();
        Assert.DoesNotContain("secret-token", text);
        Assert.Contains("accessToken=" + TokenMask.Token, text);
        Assert.Contains("host=mq.example.invalid", text);
        Assert.Contains("connectionName=of-sdk-53-1", text);
    }

    [Fact]
    public void TheFeedsSettingsComeFromItsConfiguration()
    {
        var configuration = new TestFeedOptionsConfiguration
        {
            Host = "mq.example.invalid",
            Port = 5671,
            AccessToken = "secret-token",
            HttpClientTimeout = 30,
            Options = new FeedOptions
            {
                AmqpPrefetch = 50,
                MaxMessageSize = 4096
            }
        };
        FeedSettings feed = FeedSettings.From(configuration);
        AmqpSettings settings = AmqpSettings.Of(feed, "of-sdk-53-1");
        Assert.Equal("mq.example.invalid", settings.Host);
        Assert.Equal(configuration.Port, settings.Port);
        Assert.Equal("secret-token", settings.AccessToken);
        Assert.Null(settings.TrustedCertificates);
        Assert.Equal("of-sdk-53-1", settings.ConnectionName);
        Assert.Equal(4096, settings.MaxMessageSize);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.Heartbeat);
        Assert.Equal(feed.HttpClientTimeout, settings.StepLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), settings.CloseGrace);
        Assert.Equal(TimeSpan.FromSeconds(8), settings.CloseLimit);

        using var key = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        using var own = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=own authority",
                key,
                System.Security.Cryptography.HashAlgorithmName.SHA256)
            .CreateSelfSigned(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var withItsOwnTrust = new TestFeedOptionsConfiguration
        {
            Host = "mq.example.invalid",
            Port = 5671,
            AccessToken = "secret-token",
            Options = new FeedOptions
            {
                MessagingTrustedCertificates = new[] { own }
            }
        };
        AmqpSettings ownSettings = AmqpSettings.Of(FeedSettings.From(withItsOwnTrust), "of-sdk-53-1");
        Assert.NotNull(ownSettings.TrustedCertificates);
        Assert.Single(ownSettings.TrustedCertificates!);
        Assert.Equal(own.RawData, ownSettings.TrustedCertificates![0].RawData);
    }

    [Fact]
    public void AShutdownOfTheLibraryKeepsTheMaskedCause()
    {
        var mask = new TokenMask("secret-token");
        var reason = new ShutdownEventArgs(
            ShutdownInitiator.Library,
            0,
            "the connection broke",
            new IOException("broken for secret-token"));
        BrokerFailure failure = Failures.FromShutdown(reason, mask);
        Assert.Equal(Failure.Network, failure.Kind);
        Assert.Equal(0, failure.ReplyCode);
        Assert.Equal("broken for <access token>", failure.Reason);
        Assert.NotNull(failure.Exception);
        Assert.DoesNotContain("secret-token", failure.Exception!.ToString());
        Assert.Contains(TokenMask.Token, failure.Exception.ToString());
    }

    [Fact]
    public void AShutdownOfTheLibraryWithoutACauseUsesItsReplyText()
    {
        var mask = new TokenMask("secret-token");
        BrokerFailure empty = Failures.FromShutdown(
            new ShutdownEventArgs(ShutdownInitiator.Library, 0, string.Empty),
            mask);
        Assert.Equal(Failure.Network, empty.Kind);
        Assert.Equal(0, empty.ReplyCode);
        Assert.Equal("the connection was lost", empty.Reason);
        Assert.NotNull(empty.Exception);
        Assert.DoesNotContain("secret-token", empty.Exception!.ToString());

        BrokerFailure withToken = Failures.FromShutdown(
            new ShutdownEventArgs(ShutdownInitiator.Library, 0, "lost for secret-token"),
            mask);
        Assert.Equal(Failure.Network, withToken.Kind);
        Assert.Equal(0, withToken.ReplyCode);
        Assert.Equal("lost for <access token>", withToken.Reason);
        Assert.NotNull(withToken.Exception);
        Assert.DoesNotContain("secret-token", withToken.Exception!.ToString());
        Assert.Contains(TokenMask.Token, withToken.Exception.ToString());
    }

    [Fact]
    public void AShutdownOfThePeerKeepsItsCodeAndMaskedReason()
    {
        var mask = new TokenMask("secret-token");
        BrokerFailure refused = Failures.FromShutdown(
            new ShutdownEventArgs(
                ShutdownInitiator.Peer,
                403,
                "ACCESS_REFUSED - Login was refused for user 'secret-token'"),
            mask);
        Assert.Equal(Failure.Refused, refused.Kind);
        Assert.Equal(403, refused.ReplyCode);
        Assert.Equal("403 ACCESS_REFUSED - Login was refused for user '<access token>'", refused.Reason);
        Assert.NotNull(refused.Exception);
        Assert.DoesNotContain("secret-token", refused.Exception!.ToString());
        Assert.Contains(TokenMask.Token, refused.Exception.ToString());

        BrokerFailure atLimit = Failures.FromShutdown(
            new ShutdownEventArgs(ShutdownInitiator.Peer, 530, "NOT_ALLOWED - connection limit (5) is reached"),
            mask);
        Assert.Equal(Failure.Resources, atLimit.Kind);
        Assert.Equal(530, atLimit.ReplyCode);
        Assert.Equal("530 NOT_ALLOWED - connection limit (5) is reached", atLimit.Reason);
    }

    private static OperationInterruptedException Closed(int code, string text) =>
        new(new ShutdownEventArgs(ShutdownInitiator.Peer, (ushort)code, text));

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }
}
