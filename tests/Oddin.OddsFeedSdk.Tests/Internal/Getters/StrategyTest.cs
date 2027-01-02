using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Getters;

/// <summary>
/// What the three ways of a getter do with a value, null and each kind of failure under both
/// strategies, what they log, and what Found does with a missing item.
/// </summary>
public sealed class StrategyTest
{
    private const string What = "market description";
    private static readonly object Of = 42;
    private static readonly object Inside = "[en]";

    public enum Way
    {
        Read,
        Call,
        Quiet,
    }

    public enum Kind
    {
        Value,
        Null,
        Communication,
        Other,
        Disposed,
        Canceled,
        ThrownCommunication,
        ThrownOther,
        ThrownDisposed,
        ThrownCanceled,
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (var way in Enum.GetValues<Way>())
        {
            foreach (var strategy in Enum.GetValues<ExceptionHandlingStrategy>())
            {
                foreach (var kind in Enum.GetValues<Kind>())
                    yield return [way, strategy, kind];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EachWayAnswersAsTheStrategySays(Way way, ExceptionHandlingStrategy strategy, Kind kind)
    {
        var factory = new RecordingLoggerFactory();
        var subject = new Strategy(strategy, factory.CreateLogger("test"));
        Exception? failure = kind switch
        {
            Kind.Communication or Kind.ThrownCommunication => new CommunicationException("api failed"),
            Kind.Other or Kind.ThrownOther => new InvalidOperationException("other failed"),
            Kind.Disposed or Kind.ThrownDisposed => new ObjectDisposedException("api"),
            Kind.Canceled or Kind.ThrownCanceled => new OperationCanceledException("cancelled"),
            _ => null,
        };
        Func<ValueTask<string?>> reader = kind switch
        {
            Kind.Value => () => new ValueTask<string?>("value"),
            Kind.Null => () => new ValueTask<string?>((string?)null),
            Kind.Communication or Kind.Other or Kind.Disposed or Kind.Canceled =>
                () => ValueTask.FromException<string?>(failure!),
            Kind.ThrownCommunication or Kind.ThrownOther or Kind.ThrownDisposed or Kind.ThrownCanceled =>
                () => throw failure!,
            _ => throw new InvalidOperationException("unknown kind"),
        };
        Func<ValueTask<string?>> call = way switch
        {
            Way.Read => () => subject.ReadAsync(reader, What, Of),
            Way.Call => () => subject.CallAsync(reader, What, Of),
            Way.Quiet => () => subject.QuietlyAsync(reader, What, Of),
            _ => throw new InvalidOperationException("unknown way"),
        };
        var task = Run(call);

        if (kind is Kind.Value or Kind.Null)
        {
            Assert.Equal(kind == Kind.Value ? "value" : null, await task.OrHang("the strategy call"));
            Assert.Empty(factory.Lines);
            return;
        }

        var passes = kind is Kind.Disposed or Kind.Canceled or Kind.ThrownDisposed or Kind.ThrownCanceled;
        if (passes)
        {
            if (kind is Kind.Disposed or Kind.ThrownDisposed)
            {
                var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => task.OrHang("the strategy call"));
                Assert.Same(failure, thrown);
            }
            else
            {
                var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => task.OrHang("the strategy call"));
                Assert.Same(failure, thrown);
            }

            Assert.Empty(factory.Lines);
            return;
        }

        var wraps = way == Way.Read && kind is Kind.Communication or Kind.ThrownCommunication;
        if (strategy == ExceptionHandlingStrategy.THROW && way != Way.Quiet) // quiet under either
        {
            if (wraps)
            {
                var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(() => task.OrHang("the strategy call"));
                AssertItemNotFound(thrown, failure!);
            }
            else if (kind is Kind.Communication or Kind.ThrownCommunication)
            {
                var thrown = await Assert.ThrowsAsync<CommunicationException>(() => task.OrHang("the strategy call"));
                Assert.Same(failure, thrown);
            }
            else
            {
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => task.OrHang("the strategy call"));
                Assert.Same(failure, thrown);
            }

            Assert.Empty(factory.Lines);
            return;
        }

        Assert.Null(await task.OrHang("the strategy call"));
        var line = Assert.Single(factory.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        if (way == Way.Quiet)
        {
            Assert.Equal(What + " " + Of + " not read, null returned as in 0.0.x", line.Text);
            Assert.Same(failure, line.Exception);
        }
        else
        {
            Assert.Equal(
                What + " " + Of + " not read, null returned as the exception handling strategy is CATCH",
                line.Text);
            if (wraps)
            {
                var wrapped = Assert.IsType<ItemNotFoundException>(line.Exception);
                AssertItemNotFound(wrapped, failure!);
            }
            else
            {
                Assert.Same(failure, line.Exception);
            }
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public void FoundReturnsAValueUnderEitherStrategy(ExceptionHandlingStrategy strategy)
    {
        var factory = new RecordingLoggerFactory();
        var subject = new Strategy(strategy, factory.CreateLogger("test"));
        Assert.Equal("value", subject.Found("value", What, Of, Inside));
        Assert.Empty(factory.Lines);
    }

    [Fact]
    public void FoundNullThrowsItemNotFoundUnderThrowWithTheMessageAndId()
    {
        var factory = new RecordingLoggerFactory();
        var subject = new Strategy(ExceptionHandlingStrategy.THROW, factory.CreateLogger("test"));
        var thrown = Assert.Throws<ItemNotFoundException>(() => subject.Found<string>(null, What, Of, Inside));
        Assert.Equal(Of.ToString(), thrown.Id);
        Assert.Equal(What + " " + Of + " not found in " + Inside, thrown.Message);
        Assert.Null(thrown.InnerException);
        Assert.Empty(factory.Lines);
    }

    [Fact]
    public void FoundNullReturnsNullUnderCatch()
    {
        var factory = new RecordingLoggerFactory();
        var subject = new Strategy(ExceptionHandlingStrategy.CATCH, factory.CreateLogger("test"));
        Assert.Null(subject.Found<string>(null, What, Of, Inside));
        Assert.Empty(factory.Lines);
    }

    [Fact]
    public async Task EveryMessageAndLogQuotesTheOfValue()
    {
        var raw = "line\nfeed" + new string('x', 5000);
        var shown = Quoted.Short(raw);
        Assert.DoesNotContain('\n', shown);
        var failure = new CommunicationException("api failed");
        foreach (var strategy in Enum.GetValues<ExceptionHandlingStrategy>())
        {
            var factory = new RecordingLoggerFactory();
            var subject = new Strategy(strategy, factory.CreateLogger("test"));
            Func<ValueTask<string?>> reader = () => ValueTask.FromException<string?>(failure);

            var read = subject.ReadAsync(reader, What, raw);
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(() => read.AsTask());
                Assert.Equal(raw, thrown.Id);
                Assert.DoesNotContain('\n', thrown.Message);
                Assert.Contains(shown, thrown.Message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Null(await read);
                var line = Assert.Single(factory.Lines);
                Assert.DoesNotContain('\n', line.Text);
                Assert.Contains(shown, line.Text, StringComparison.Ordinal);
            }

            factory = new RecordingLoggerFactory();
            subject = new Strategy(strategy, factory.CreateLogger("test"));
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                Assert.Same(
                    failure,
                    await Assert.ThrowsAsync<CommunicationException>(
                        () => subject.CallAsync(reader, What, raw).AsTask()));
            }
            else
            {
                Assert.Null(await subject.CallAsync(reader, What, raw));
                var callLine = Assert.Single(factory.Lines);
                Assert.DoesNotContain('\n', callLine.Text);
                Assert.Contains(shown, callLine.Text, StringComparison.Ordinal);
            }

            factory = new RecordingLoggerFactory();
            subject = new Strategy(strategy, factory.CreateLogger("test"));
            Assert.Null(await subject.QuietlyAsync(reader, What, raw));
            var quietLine = Assert.Single(factory.Lines);
            Assert.DoesNotContain('\n', quietLine.Text);
            Assert.Contains(shown, quietLine.Text, StringComparison.Ordinal);

            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var found = Assert.Throws<ItemNotFoundException>(
                    () => subject.Found<string>(null, What, raw, Inside));
                Assert.Equal(raw, found.Id);
                Assert.DoesNotContain('\n', found.Message);
                Assert.Contains(shown, found.Message, StringComparison.Ordinal);
            }
        }
    }

    private static async Task<string?> Run(Func<ValueTask<string?>> call) => await call();

    private static void AssertItemNotFound(ItemNotFoundException thrown, Exception cause)
    {
        Assert.Equal(Of.ToString(), thrown.Id);
        Assert.Equal(What + " " + Of + " could not be loaded: " + cause.Message, thrown.Message);
        Assert.Same(cause, thrown.InnerException);
    }
}
