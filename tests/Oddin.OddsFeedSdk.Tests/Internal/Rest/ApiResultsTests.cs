using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

#pragma warning disable VSTHRD002 // Blocking an observer or a helper until a signal is the point of these tests.

/// <summary>The stream of API results: the queue, the limits, the subscribers and the dispose.</summary>
public class ApiResultsTests
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");

    [Fact]
    public void TheLimitsAreTheConstants()
    {
        Assert.Equal(1_000, ApiResults.MaxResults);
        Assert.Equal(32L * 1024 * 1024, ApiResults.MaxBytes);
    }

    [Fact]
    public async Task TheThreadStartsWithTheFirstSubscriptionAndIsBackgroundWithAName()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        Assert.False(results.HasThread);
        Assert.Equal(0, results.Publish(Result("before")));
        Assert.False(results.HasThread);

        var first = new CollectingObserver<IRequestResult<string>>();
        var second = new CollectingObserver<IRequestResult<string>>();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        Assert.True(results.HasThread);
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
        Assert.True(results.HasThread);

        results.Publish(Result("one"));
        await first.WaitForCountAsync(1).OrHang("the first result");
        await second.WaitForCountAsync(1).OrHang("the second result");

        Assert.Equal(first.LastThreadId, second.LastThreadId);
        Assert.True(first.LastThreadIsBackground);
        Assert.Equal("oddsfeed-api-results", first.LastThreadName);
        firstSubscription.Dispose();
        secondSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task ASubscriberGetsOnlyResultsOfItsTypeAndEveryOneThroughVariance()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var strings = new CollectingObserver<IRequestResult<string>>();
        var all = new CollectingObserver<IRequestResult<object>>();
        var stringSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(strings);
        var allSubscription = results.SubscribeForClass<IRequestResult<object>>().Subscribe(all);

        results.Publish(Result("a"));
        results.Publish(EmptyResult("object"));
        results.Publish(Result("c"));

        await all.WaitForCountAsync(3).OrHang("the object subscriber");
        await strings.WaitForCountAsync(2).OrHang("the string subscriber");

        Assert.Equal(["a", "c"], strings.Items.Select(item => item.RawData));
        Assert.Equal(["a", "object", "c"], all.Items.Select(item => item.RawData));
        Assert.IsAssignableFrom<IRequestResult<string>>(all.Items[0]);
        Assert.IsType<RequestResult<object>>(all.Items[1]);
        stringSubscription.Dispose();
        allSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task AResultPublishedBeforeASubscriptionIsNotDeliveredToIt()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        Assert.Equal(0, results.Publish(Result("zero")));

        var first = new CollectingObserver<IRequestResult<string>>();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        results.Publish(Result("one"));
        await first.WaitForCountAsync(1).OrHang("the first result");

        var second = new CollectingObserver<IRequestResult<string>>();
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
        results.Publish(Result("two"));
        await second.WaitForCountAsync(1).OrHang("the second subscriber");
        await first.WaitForCountAsync(2).OrHang("the first subscriber");

        Assert.Equal(["two"], second.Items.Select(item => item.RawData));
        Assert.Equal(["one", "two"], first.Items.Select(item => item.RawData));
        firstSubscription.Dispose();
        secondSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task AResultQueuedBeforeASubscriptionIsNotDeliveredToIt()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var hold = new Hold();
        var first = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        results.Publish(Result("one"));
        await hold.Entered.OrHang("the blocked observer");
        results.Publish(Result("two"));

        var second = new CollectingObserver<IRequestResult<string>>();
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
        hold.Release();
        await first.WaitForCountAsync(2).OrHang("the first observer");
        results.Publish(Result("three"));
        await second.WaitForCountAsync(1).OrHang("the second subscriber");

        Assert.Equal(["three"], second.Items.Select(item => item.RawData));
        Assert.Equal(["one", "two", "three"], first.Items.Select(item => item.RawData));
        firstSubscription.Dispose();
        secondSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task TwoSubscribersShareTheThreadAndTheSecondGetsAResultAfterTheFirstReturned()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var hold = new Hold();
        var events = new List<string>();
        var eventsGate = new object();
        void Record(string what)
        {
            lock (eventsGate)
                events.Add(what);
        }

        var first = new CollectingObserver<IRequestResult<string>>(
            onNext: _ =>
            {
                Record("first-start");
                hold.Wait();
                Record("first-end");
            });
        var second = new CollectingObserver<IRequestResult<string>>(onNext: _ => Record("second"));
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);

        results.Publish(Result("one"));
        await hold.Entered.OrHang("the first observer");
        Assert.Equal(0, second.Count);

        var third = new CollectingObserver<IRequestResult<string>>();
        IDisposable? thirdSubscription = null;
        await Task.Run(() =>
        {
            thirdSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(third);
        }, TestContext.Current.CancellationToken).OrHang("the third subscription while the first observer is blocked");

        results.Publish(Result("two"));
        hold.Release();
        await second.WaitForCountAsync(2).OrHang("the second subscriber");
        await third.WaitForCountAsync(1).OrHang("the third subscriber");

        string[] snapshot;
        lock (eventsGate)
            snapshot = events.ToArray();
        Assert.Equal("first-start", snapshot[0]);
        Assert.Equal("first-end", snapshot[1]);
        Assert.Equal("second", snapshot[2]);
        Assert.Equal(["two"], third.Items.Select(item => item.RawData));
        Assert.Equal(["one", "two"], second.Items.Select(item => item.RawData));
        firstSubscription.Dispose();
        secondSubscription.Dispose();
        thirdSubscription!.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task AnObserverThatThrowsFromOnNextOrOnCompletedIsLoggedAndStaysSubscribed()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs);
        var nextFailure = new InvalidOperationException("next");
        var completedFailure = new InvalidOperationException("completed");
        var throwing = new ThrowingObserver<IRequestResult<string>>(nextFailure, completedFailure);
        var other = new CollectingObserver<IRequestResult<string>>();
        var throwingSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(throwing);
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await other.WaitForCountAsync(1).OrHang("the other observer");
        Assert.Equal(1, throwing.NextCalls);
        Assert.Contains(logs.Lines, line => line.Level == LogLevel.Error && ReferenceEquals(line.Exception, nextFailure));

        results.Publish(Result("two"));
        await other.WaitForCountAsync(2).OrHang("the other observer again");
        Assert.Equal(2, throwing.NextCalls);
        Assert.Equal(["one", "two"], other.Items.Select(item => item.RawData));
        Assert.Equal(0, throwing.ErrorCalls);
        Assert.Equal(0, other.ErrorCount);

        results.Dispose();
        await results.Ended.OrHang("the stream end");
        Assert.Equal(1, throwing.CompletedCalls);
        Assert.Equal(1, other.CompletedCount);
        Assert.Contains(
            logs.Lines,
            line => line.Level == LogLevel.Error && ReferenceEquals(line.Exception, completedFailure));
        Assert.Equal(0, throwing.ErrorCalls);
        Assert.Equal(0, other.ErrorCount);

        var afterFailure = new InvalidOperationException("after");
        var after = new ThrowingObserver<IRequestResult<string>>(afterFailure, afterFailure);
        var afterSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(after);
        Assert.Equal(1, after.CompletedCalls);
        Assert.Contains(logs.Lines, line => line.Level == LogLevel.Error && ReferenceEquals(line.Exception, afterFailure));
        Assert.Equal(0, after.ErrorCalls);
        afterSubscription.Dispose();
        throwingSubscription.Dispose();
        otherSubscription.Dispose();
    }

    [Fact]
    public async Task AThrowingLoggerDoesNotStopTheOtherObserverWhenOnNextThrows()
    {
        var logs = new ThrowingLoggerFactory();
        using var results = new ApiResults(logs);
        var failure = new InvalidOperationException("next");
        var throwing = new ThrowingObserver<IRequestResult<string>>(failure, failure);
        var other = new CollectingObserver<IRequestResult<string>>();
        var throwingSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(throwing);
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await other.WaitForCountAsync(1).OrHang("the other observer");
        Assert.Equal(1, throwing.NextCalls);
        Assert.Equal(1, logs.Calls);

        results.Publish(Result("two"));
        await other.WaitForCountAsync(2).OrHang("the other observer again");

        Assert.Equal(["one", "two"], other.Items.Select(item => item.RawData));
        Assert.Equal(2, throwing.NextCalls);
        Assert.Equal(2, logs.Calls);
        Assert.True(results.HasThread);
        Assert.False(results.Ended.IsCompleted);

        results.Dispose();
        await results.Ended.OrHang("the stream end");
        Assert.Equal(1, other.CompletedCount);
        Assert.Equal(1, throwing.CompletedCalls);
        Assert.Equal(3, logs.Calls);
        throwingSubscription.Dispose();
        otherSubscription.Dispose();
    }

    [Fact]
    public async Task AThrowingLoggerDoesNotStopTheOtherObserverWhenOnCompletedThrows()
    {
        var logs = new ThrowingLoggerFactory();
        using var results = new ApiResults(logs);
        var failure = new InvalidOperationException("completed");
        var throwing = new CollectingObserver<IRequestResult<string>>(onCompleted: () => throw failure);
        var other = new CollectingObserver<IRequestResult<string>>();
        var throwingSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(throwing);
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await other.WaitForCountAsync(1).OrHang("the other observer");
        results.Dispose();
        await results.Ended.OrHang("the stream end");

        Assert.Equal(1, throwing.CompletedCount);
        Assert.Equal(1, other.CompletedCount);
        Assert.Equal(1, logs.Calls);
        throwingSubscription.Dispose();
        otherSubscription.Dispose();
    }

    [Fact]
    public void AThrowingLoggerDoesNotBreakASubscriptionAfterTheClose()
    {
        var logs = new ThrowingLoggerFactory();
        using var results = new ApiResults(logs);
        results.Dispose();
        var failure = new InvalidOperationException("after");
        var after = new ThrowingObserver<IRequestResult<string>>(failure, failure);

        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(after);

        Assert.Equal(1, after.CompletedCalls);
        Assert.Equal(1, logs.Calls);
        Assert.True(results.Ended.IsCompleted);
        subscription.Dispose();
    }

    [Fact]
    public async Task AThrowingLoggerDoesNotBreakAPublishThatDrops()
    {
        var countLogs = new ThrowingLoggerFactory();
        using (var results = new ApiResults(countLogs, maxResults: 1, maxBytes: 1024))
        {
            var observer = new HeldObserver();
            using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
            results.Publish(Result("delivered"));
            await observer.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("waiting")));
            Assert.Equal(0, results.Dropped);
            Assert.Equal(0, countLogs.Calls);

            Assert.NotEqual(0, results.Publish(Result("newest")));
            Assert.Equal(1, results.Dropped);
            Assert.Equal(1, countLogs.Calls);
            observer.Release();
            await observer.WaitForCountAsync(2).OrHang("the delivered results");
            results.Dispose();
            await results.Ended.OrHang("the stream end");
            observer.AssertDidNotTimeOut();
        }

        var byteLogs = new ThrowingLoggerFactory();
        using (var results = new ApiResults(byteLogs, maxResults: 10, maxBytes: 10))
        {
            var observer = new HeldObserver();
            using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
            results.Publish(Result("delivered", bodyBytes: 0));
            await observer.Entered.OrHang("the held observer");

            Assert.Equal(0, results.Publish(Result("over", bodyBytes: 11)));
            Assert.Equal(1, results.Dropped);
            Assert.Equal(1, byteLogs.Calls);
            observer.Release();
            await observer.WaitForCountAsync(1).OrHang("the delivered results");
            results.Dispose();
            await results.Ended.OrHang("the stream end");
            observer.AssertDidNotTimeOut();
        }
    }

    [Fact]
    public async Task DisposingASubscriptionFromInsideOnNextIsIdempotentAndStopsFurtherResults()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        IDisposable? subscription = null;
        var disposed = new CollectingObserver<IRequestResult<string>>(
            onNext: _ =>
            {
                subscription!.Dispose();
                subscription!.Dispose();
            });
        subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(disposed);
        var other = new CollectingObserver<IRequestResult<string>>();
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await other.WaitForCountAsync(1).OrHang("the other observer");
        results.Publish(Result("two"));
        await other.WaitForCountAsync(2).OrHang("the other observer again");

        Assert.Equal(["one"], disposed.Items.Select(item => item.RawData));
        Assert.Equal(0, disposed.CompletedCount);
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        Assert.Equal(0, disposed.CompletedCount);
        Assert.Equal(1, other.CompletedCount);
        otherSubscription.Dispose();
    }

    [Fact]
    public async Task DisposingASubscriptionWhileItIsBlockedReturnsWithoutWaitingAndNoOnCompletedFollows()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var hold = new Hold();
        var blocked = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var other = new CollectingObserver<IRequestResult<string>>();
        var blockedSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(blocked);
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await hold.Entered.OrHang("the blocked observer");
        await Task.Run(blockedSubscription.Dispose, TestContext.Current.CancellationToken)
            .OrHang("the subscription dispose while OnNext is blocked");
        results.Publish(Result("two"));
        hold.Release();
        await other.WaitForCountAsync(2).OrHang("the other observer");

        Assert.Equal(["one"], blocked.Items.Select(item => item.RawData));
        Assert.Equal(0, blocked.CompletedCount);
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
        Assert.Equal(0, blocked.CompletedCount);
        Assert.Equal(1, other.CompletedCount);
        otherSubscription.Dispose();
    }

    [Fact]
    public async Task ADisposedSubscriptionLetsGoOfItsObserver()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var (subscription, weak) = SubscribeObserver(results);
        subscription.Dispose();
        AssertCollected(weak, "the disposed subscription's observer");
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task ADisposedSubscriptionIsLetGoOfByTheStream()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var weak = SubscribeDisposeAndDropSubscription(results);
        AssertCollected(weak, "the disposed subscription");
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public void ADisposedStreamIsCollectedWhileItsDisposedSubscriptionIsStillHeld()
    {
        var (weak, subscription) = CreateSubscribeDisposeAndHoldSubscription();
        AssertCollected(weak, "the disposed stream");
        subscription.Dispose();

        var (disposedWeak, disposedSubscription) = CreateDisposedSubscriptionAndDisposeStream();
        AssertCollected(disposedWeak, "the disposed stream with a subscription disposed before it");
        disposedSubscription.Dispose();
    }

    [Fact]
    public async Task TheCloseLetsTheWaitingResultsGoWhileAnObserverStillHoldsTheThread()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var observer = new HeldObserver();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        results.Publish(Result("delivered"));
        await observer.Entered.OrHang("the held observer");

        var waiting = PublishOne(results);
        results.Dispose();
        AssertCollected(waiting, "the result that waited at the close");
        Assert.False(results.Ended.IsCompleted);

        observer.Release();
        await results.Ended.OrHang("the stream end");
        observer.AssertDidNotTimeOut();
        subscription.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleStreamDoesNotKeepTheLastDeliveredResult(bool unsubscribe)
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var delivered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new CallbackObserver<IRequestResult<string>>(_ => delivered.TrySetResult(Thread.CurrentThread));
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        var last = PublishOne(results);
        var thread = await delivered.Task.OrHang("the delivery");
        if (unsubscribe)
            subscription.Dispose();
        await Task.Run(
            () => SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0),
            TestContext.Current.CancellationToken).OrHang("the idle thread");

        AssertCollected(last, "the delivered result");
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PublishOne(ApiResults results)
    {
        var result = Result("waiting");
        Assert.NotEqual(0, results.Publish(result));
        return new WeakReference(result);
    }

    [Fact]
    public async Task ASubscriptionDisposedWhileAResultIsDeliveredToAnotherGetsNoOnNext()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs);
        var hold = new Hold();
        var first = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var second = new CollectingObserver<IRequestResult<string>>();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);

        results.Publish(Result("one"));
        await hold.Entered.OrHang("the blocked observer");
        secondSubscription.Dispose();
        hold.Release();
        await first.WaitForCountAsync(1).OrHang("the first observer");
        results.Publish(Result("two"));
        await first.WaitForCountAsync(2).OrHang("the first observer again");

        Assert.Empty(second.Items);
        Assert.Equal(0, second.CompletedCount);
        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Error);
        firstSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task ASubscriptionDisposedWhileAnotherIsCompletedGetsNoOnCompletedOrError()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs);
        var hold = new Hold();
        var first = new CollectingObserver<IRequestResult<string>>(onCompleted: () => hold.Wait());
        var second = new CollectingObserver<IRequestResult<string>>();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);

        results.Dispose();
        await hold.Entered.OrHang("the first OnCompleted");
        secondSubscription.Dispose();
        hold.Release();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();

        Assert.Equal(1, first.CompletedCount);
        Assert.Equal(0, second.CompletedCount);
        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Error);
        firstSubscription.Dispose();
    }

    [Fact]
    public async Task ADisposedSubscriptionGetsNoOnCompletedWhenTheStreamDisposes()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs);
        var observer = new CollectingObserver<IRequestResult<string>>();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        subscription.Dispose();
        subscription.Dispose();
        Assert.Equal(0, results.Publish(Result("after the only subscription")));
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        Assert.Equal(0, observer.CompletedCount);
        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task DisposeOfTheStreamCompletesSubscribersAfterRunningOnNextAndDropsTheQueue()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var hold = new Hold();
        var blocked = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var other = new CollectingObserver<IRequestResult<string>>();
        var blockedSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(blocked);
        var otherSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(other);

        results.Publish(Result("one"));
        await hold.Entered.OrHang("the blocked observer");
        results.Publish(Result("two"));
        results.Publish(Result("three"));

        await Task.Run(results.Dispose, TestContext.Current.CancellationToken)
            .OrHang("the stream dispose while OnNext is blocked");
        results.Dispose();
        Assert.False(results.Ended.IsCompleted);
        Assert.Equal(0, other.Count);
        Assert.Equal(0, results.Publish(Result("during")));

        hold.Release();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();

        Assert.Equal(["one"], blocked.Items.Select(item => item.RawData));
        Assert.Empty(other.Items);
        Assert.Equal(1, blocked.CompletedCount);
        Assert.Equal(1, other.CompletedCount);
        Assert.Equal(blocked.LastThreadId, blocked.CompletedThreadId);
        Assert.Equal(blocked.LastThreadId, other.CompletedThreadId);
        Assert.Equal(0, results.Publish(Result("after")));
        blockedSubscription.Dispose();
        otherSubscription.Dispose();
    }

    [Fact]
    public async Task DisposeInsideOnNextCompletesOnTheStreamThreadAfterItReturns()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var events = new List<string>();
        var eventsGate = new object();
        void Record(string what)
        {
            lock (eventsGate)
                events.Add(what);
        }

        var observer = new CollectingObserver<IRequestResult<string>>(
            onNext: _ =>
            {
                Record("next-start");
                results.Dispose();
                results.Dispose();
                Record("next-end");
            },
            onCompleted: () => Record("completed"));
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        results.Publish(Result("one"));
        results.Publish(Result("two"));
        await results.Ended.OrHang("the stream end");

        string[] snapshot;
        lock (eventsGate)
            snapshot = events.ToArray();
        Assert.Equal(["next-start", "next-end", "completed"], snapshot);
        Assert.Equal(["one"], observer.Items.Select(item => item.RawData));
        Assert.Equal(1, observer.CompletedCount);
        Assert.Equal(observer.LastThreadId, observer.CompletedThreadId);
        Assert.Equal(0, results.Publish(Result("after")));
        subscription.Dispose();
    }

    [Fact]
    public void DisposeWithoutASubscriptionEndsAtOnceAndPublishingAfterItDoesNothing()
    {
        var results = new ApiResults(NullLoggerFactory.Instance);
        results.Dispose();
        results.Dispose();
        Assert.True(results.Ended.IsCompleted);
        Assert.Equal(0, results.Publish(Result("after")));

        var observer = new CollectingObserver<IRequestResult<string>>();
        var thread = Environment.CurrentManagedThreadId;
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        Assert.Equal(1, observer.CompletedCount);
        Assert.Equal(thread, observer.CompletedThreadId);
        Assert.Empty(observer.Items);
        Assert.Equal(0, results.Publish(Result("still after")));
        subscription.Dispose();
        subscription.Dispose();
        Assert.Equal(0, observer.CompletedCount - 1);
    }

    [Fact]
    public async Task ResultsWaitUpToTheLimitAndThenTheOldestWaitingOneIsDropped()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs);
        var observer = new HeldObserver();
        using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        results.Publish(Result("delivered"));
        await observer.Entered.OrHang("the held observer");
        for (var i = 1; i <= ApiResults.MaxResults; i++)
            Assert.NotEqual(0, results.Publish(Result(i.ToString(CultureInfo.InvariantCulture))));
        Assert.Equal(0, results.Dropped);
        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Warning);

        Assert.NotEqual(0, results.Publish(Result("newest")));
        Assert.Equal(1, results.Dropped);
        Assert.Single(logs.Lines, line => line.Level == LogLevel.Warning);

        observer.Release();
        await observer.WaitForCountAsync(ApiResults.MaxResults + 1).OrHang("the delivered results");
        Assert.Equal(
            Enumerable.Range(2, ApiResults.MaxResults - 1)
                .Select(i => i.ToString(CultureInfo.InvariantCulture))
                .Prepend("delivered")
                .Append("newest"),
            observer.Items.Select(item => item.RawData));
        observer.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task ADroppedOldestResultGivesItsBytesBack()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 1, maxBytes: 10);
        var observer = new HeldObserver();
        using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        results.Publish(Result("delivered", bodyBytes: 0));
        await observer.Entered.OrHang("the held observer");
        for (var i = 0; i < 5; i++)
            Assert.NotEqual(0, results.Publish(Result(i.ToString(CultureInfo.InvariantCulture), bodyBytes: 5)));
        Assert.Equal(4, results.Dropped);

        observer.Release();
        await observer.WaitForCountAsync(2).OrHang("the delivered results");
        Assert.Equal(["delivered", "4"], observer.Items.Select(item => item.RawData));
        observer.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task AResultWhoseBodyHasNoRoomIsDroppedItselfAndTheWaitingOnesStay()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 3, maxBytes: 10);
        var observer = new HeldObserver();
        using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        // "é" is one character and two bytes: the bytes as they were read count, also of the one being delivered.
        results.Publish(Result("é"));
        await observer.Entered.OrHang("the held observer");
        Assert.NotEqual(0, results.Publish(Result("first", bodyBytes: 4)));
        Assert.NotEqual(0, results.Publish(Result("second", bodyBytes: 3)));
        Assert.Equal(0, results.Publish(Result("no room", bodyBytes: 2)));
        Assert.Equal(1, results.Dropped);
        Assert.NotEqual(0, results.Publish(Result("fits", bodyBytes: 1)));
        Assert.Equal(0, results.Publish(Result("no room and too many", bodyBytes: 1)));
        Assert.Equal(2, results.Dropped);

        observer.Release();
        await observer.WaitForCountAsync(4).OrHang("the delivered results");
        Assert.Equal(["é", "first", "second", "fits"], observer.Items.Select(item => item.RawData));
        observer.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task ADeliveredResultGivesItsBytesBackAndOneOverTheWholeLimitIsNeverQueued()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 3, maxBytes: 10);
        var observer = new CollectingObserver<IRequestResult<string>>();
        using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        Assert.Equal(0, results.Publish(Result("over", bodyBytes: 11)));
        Assert.NotEqual(0, results.Publish(Result("whole", bodyBytes: 10)));
        await observer.WaitForCountAsync(1).OrHang("the first result");

        // The bytes come back right after OnNext returned: a result without a body is delivered after that.
        Assert.NotEqual(0, results.Publish(Result("marker", bodyBytes: 0)));
        await observer.WaitForCountAsync(2).OrHang("the marker");
        Assert.NotEqual(0, results.Publish(Result("again", bodyBytes: 10)));
        await observer.WaitForCountAsync(3).OrHang("the last result");
        Assert.Equal(1, results.Dropped);
        Assert.Equal(["whole", "marker", "again"], observer.Items.Select(item => item.RawData));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASubscriberThatLeavesWhileOnNextRunsFreesItsRoomByCount(bool leaveInsideOnNext)
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 2, maxBytes: 1024);
        var filled = new Hold();
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? firstSubscription = null;
        Action? onNext = null;
        if (leaveInsideOnNext)
        {
            onNext = () =>
            {
                filled.Wait();
                firstSubscription!.Dispose();
                left.TrySetResult();
            };
        }

        var first = new HeldObserver(onNext);
        firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        try
        {
            results.Publish(Result("delivered"));
            await first.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("waiting-1")));
            Assert.NotEqual(0, results.Publish(Result("waiting-2")));
            Assert.Equal(0, results.Dropped);

            if (leaveInsideOnNext)
            {
                filled.Release();
                await left.Task.OrHang("the leaving inside OnNext");
            }
            else
            {
                await Task.Run(firstSubscription.Dispose, TestContext.Current.CancellationToken)
                    .OrHang("the leaving subscription");
            }

            var second = new CollectingObserver<IRequestResult<string>>();
            using var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
            Assert.NotEqual(0, results.Publish(Result("new-1")));
            Assert.NotEqual(0, results.Publish(Result("new-2")));
            Assert.Equal(0, results.Dropped);

            first.Release();
            await second.WaitForCountAsync(2).OrHang("the second subscriber");
            Assert.Equal(["new-1", "new-2"], second.Items.Select(item => item.RawData));
            Assert.Equal(0, results.Dropped);
            filled.AssertDidNotTimeOut();
            first.AssertDidNotTimeOut();
        }
        finally
        {
            filled.Release();
            first.Release();
            firstSubscription.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASubscriberThatLeavesWhileOnNextRunsFreesItsBytes(bool leaveInsideOnNext)
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 10, maxBytes: 10);
        var filled = new Hold();
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? firstSubscription = null;
        Action? onNext = null;
        if (leaveInsideOnNext)
        {
            onNext = () =>
            {
                filled.Wait();
                firstSubscription!.Dispose();
                left.TrySetResult();
            };
        }

        var first = new HeldObserver(onNext);
        firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        try
        {
            results.Publish(Result("delivered", bodyBytes: 4));
            await first.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("waiting-1", bodyBytes: 3)));
            Assert.NotEqual(0, results.Publish(Result("waiting-2", bodyBytes: 3)));
            Assert.Equal(0, results.Dropped);

            if (leaveInsideOnNext)
            {
                filled.Release();
                await left.Task.OrHang("the leaving inside OnNext");
            }
            else
            {
                await Task.Run(firstSubscription.Dispose, TestContext.Current.CancellationToken)
                    .OrHang("the leaving subscription");
            }

            var second = new CollectingObserver<IRequestResult<string>>();
            using var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);

            // The result being delivered still holds 4 bytes: 6 fit exactly, 7 is one byte more.
            Assert.Equal(0, results.Publish(Result("over", bodyBytes: 7)));
            Assert.Equal(1, results.Dropped);
            Assert.NotEqual(0, results.Publish(Result("fits", bodyBytes: 6)));
            Assert.Equal(1, results.Dropped);

            first.Release();
            await second.WaitForCountAsync(1).OrHang("the second subscriber");
            Assert.Equal(["fits"], second.Items.Select(item => item.RawData));
            filled.AssertDidNotTimeOut();
            first.AssertDidNotTimeOut();
        }
        finally
        {
            filled.Release();
            first.Release();
            firstSubscription.Dispose();
        }
    }

    [Fact]
    public async Task ASubscriberOfAnotherTypeStaysWhileTheLeavingOneGivesItsRoomBack()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 10, maxBytes: 10);
        var strings = new HeldObserver();
        var stringSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(strings);
        var objects = new CollectingObserver<IRequestResult<object>>();
        var objectSubscription = results.SubscribeForClass<IRequestResult<object>>().Subscribe(objects);
        try
        {
            results.Publish(Result("delivered", bodyBytes: 0));
            await strings.Entered.OrHang("the held string observer");
            Assert.NotEqual(0, results.Publish(EmptyResult("object-1", bodyBytes: 4)));
            Assert.NotEqual(0, results.Publish(Result("string-1", bodyBytes: 1)));
            Assert.NotEqual(0, results.Publish(EmptyResult("object-2", bodyBytes: 4)));
            Assert.NotEqual(0, results.Publish(Result("string-2", bodyBytes: 1)));
            Assert.Equal(0, results.Dropped);

            await Task.Run(objectSubscription.Dispose, TestContext.Current.CancellationToken)
                .OrHang("the leaving object subscription");

            Assert.NotEqual(0, results.Publish(Result("fits", bodyBytes: 8)));
            Assert.Equal(0, results.Dropped);
            Assert.Equal(0, results.Publish(Result("over", bodyBytes: 1)));
            Assert.Equal(1, results.Dropped);

            strings.Release();
            await strings.WaitForCountAsync(4).OrHang("the string observer");
            Assert.Equal(
                ["delivered", "string-1", "string-2", "fits"],
                strings.Items.Select(item => item.RawData));
            Assert.Empty(objects.Items);
            strings.AssertDidNotTimeOut();
        }
        finally
        {
            strings.Release();
            objectSubscription.Dispose();
            stringSubscription.Dispose();
        }
    }

    [Fact]
    public async Task AYoungerSubscriberOfTheSameTypeKeepsOnlyTheResultsAfterItsStartByCount()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 4, maxBytes: 1024);
        var first = new HeldObserver();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        try
        {
            results.Publish(Result("delivered"));
            await first.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("old-1")));
            Assert.NotEqual(0, results.Publish(Result("old-2")));

            var second = new CollectingObserver<IRequestResult<string>>();
            using var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
            Assert.NotEqual(0, results.Publish(Result("new-1")));
            Assert.NotEqual(0, results.Publish(Result("new-2")));
            Assert.Equal(0, results.Dropped);

            await Task.Run(firstSubscription.Dispose, TestContext.Current.CancellationToken)
                .OrHang("the leaving first subscription");

            Assert.NotEqual(0, results.Publish(Result("new-3")));
            Assert.NotEqual(0, results.Publish(Result("new-4")));
            Assert.Equal(0, results.Dropped);

            first.Release();
            await second.WaitForCountAsync(4).OrHang("the second subscriber");
            Assert.Equal(
                ["new-1", "new-2", "new-3", "new-4"],
                second.Items.Select(item => item.RawData));
            Assert.Equal(0, results.Dropped);
            first.AssertDidNotTimeOut();
        }
        finally
        {
            first.Release();
            firstSubscription.Dispose();
        }
    }

    [Fact]
    public async Task AYoungerSubscriberOfTheSameTypeKeepsOnlyTheResultsAfterItsStartByBytes()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 10, maxBytes: 10);
        var first = new HeldObserver();
        var firstSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(first);
        try
        {
            results.Publish(Result("delivered", bodyBytes: 0));
            await first.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("old-1", bodyBytes: 3)));
            Assert.NotEqual(0, results.Publish(Result("old-2", bodyBytes: 3)));

            var second = new CollectingObserver<IRequestResult<string>>();
            using var secondSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(second);
            Assert.NotEqual(0, results.Publish(Result("new-1", bodyBytes: 2)));
            Assert.NotEqual(0, results.Publish(Result("new-2", bodyBytes: 2)));
            Assert.Equal(0, results.Dropped);

            await Task.Run(firstSubscription.Dispose, TestContext.Current.CancellationToken)
                .OrHang("the leaving first subscription");

            // Only the two new results stay: 4 bytes, so 6 fit exactly and 1 more is dropped.
            Assert.NotEqual(0, results.Publish(Result("fits", bodyBytes: 6)));
            Assert.Equal(0, results.Dropped);
            Assert.Equal(0, results.Publish(Result("over", bodyBytes: 1)));
            Assert.Equal(1, results.Dropped);

            first.Release();
            await second.WaitForCountAsync(3).OrHang("the second subscriber");
            Assert.Equal(["new-1", "new-2", "fits"], second.Items.Select(item => item.RawData));
            first.AssertDidNotTimeOut();
        }
        finally
        {
            first.Release();
            firstSubscription.Dispose();
        }
    }

    [Fact]
    public async Task ResultsOfATypeNoSubscriberWantsReturnZeroAndPushNothingOutAtTheCountLimit()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 2, maxBytes: 1024);
        var observer = new HeldObserver();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        try
        {
            results.Publish(Result("delivered"));
            await observer.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("one")));
            Assert.NotEqual(0, results.Publish(Result("two")));
            Assert.Equal(0, results.Dropped);

            Assert.Equal(0, results.Publish(EmptyResult("other")));
            Assert.Equal(0, results.Dropped);

            observer.Release();
            await observer.WaitForCountAsync(3).OrHang("the delivered results");
            Assert.Equal(["delivered", "one", "two"], observer.Items.Select(item => item.RawData));
            Assert.Equal(0, results.Dropped);
            observer.AssertDidNotTimeOut();
        }
        finally
        {
            observer.Release();
            subscription.Dispose();
        }
    }

    [Fact]
    public async Task ResultsOfATypeNoSubscriberWantsReturnZeroAndTakeNoBytesAtTheByteLimit()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 10, maxBytes: 6);
        var observer = new HeldObserver();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        try
        {
            results.Publish(Result("delivered", bodyBytes: 0));
            await observer.Entered.OrHang("the held observer");
            Assert.NotEqual(0, results.Publish(Result("one", bodyBytes: 2)));
            Assert.NotEqual(0, results.Publish(Result("two", bodyBytes: 2)));
            Assert.Equal(0, results.Dropped);

            Assert.Equal(0, results.Publish(EmptyResult("other", bodyBytes: 100)));
            Assert.Equal(0, results.Dropped);

            // 4 bytes are held: 2 fit exactly and 1 more is dropped.
            Assert.NotEqual(0, results.Publish(Result("fits", bodyBytes: 2)));
            Assert.Equal(0, results.Dropped);
            Assert.Equal(0, results.Publish(Result("over", bodyBytes: 1)));
            Assert.Equal(1, results.Dropped);

            observer.Release();
            await observer.WaitForCountAsync(4).OrHang("the delivered results");
            Assert.Equal(
                ["delivered", "one", "two", "fits"],
                observer.Items.Select(item => item.RawData));
            observer.AssertDidNotTimeOut();
        }
        finally
        {
            observer.Release();
            subscription.Dispose();
        }
    }

    [Fact]
    public async Task ResultsOfATypeNoSubscriberWantsThatWouldFitTakeNoRoom()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 1, maxBytes: 4);
        var observer = new HeldObserver();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        try
        {
            results.Publish(Result("delivered", bodyBytes: 0));
            await observer.Entered.OrHang("the held observer");

            Assert.Equal(0, results.Publish(EmptyResult("other", bodyBytes: 4)));
            Assert.Equal(0, results.Dropped);

            Assert.NotEqual(0, results.Publish(Result("wanted", bodyBytes: 4)));
            Assert.Equal(0, results.Dropped);

            observer.Release();
            await observer.WaitForCountAsync(2).OrHang("the delivered results");
            Assert.Equal(["delivered", "wanted"], observer.Items.Select(item => item.RawData));
            Assert.Equal(0, results.Dropped);
            observer.AssertDidNotTimeOut();
        }
        finally
        {
            observer.Release();
            subscription.Dispose();
        }
    }

    [Fact]
    public async Task AnObjectSubscriberWantsEveryType()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var all = new CollectingObserver<IRequestResult<object>>();
        using var subscription = results.SubscribeForClass<IRequestResult<object>>().Subscribe(all);

        Assert.NotEqual(0, results.Publish(Result("string")));
        Assert.NotEqual(0, results.Publish(EmptyResult("object")));
        await all.WaitForCountAsync(2).OrHang("the object subscriber");
        Assert.Equal(["string", "object"], all.Items.Select(item => item.RawData));

        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task TheThreadKeepsNoContextOfTheFirstSubscriber()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var context = new AsyncLocal<string?> { Value = "the first subscriber" };
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(
            new CallbackObserver<IRequestResult<string>>(_ => seen.TrySetResult(context.Value)));

        results.Publish(Result("one"));

        Assert.Null(await seen.Task.OrHang("the result"));
    }

    [Fact]
    public async Task DropsAreReportedForTheFirstAndThenEveryThousandth()
    {
        var logs = new RecordingLoggerFactory();
        using var results = new ApiResults(logs, maxResults: 2, maxBytes: 1024);
        var hold = new Hold();
        var observer = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);

        results.Publish(Result("1"));
        await hold.Entered.OrHang("the blocked observer");
        results.Publish(Result("2"));
        results.Publish(Result("3"));
        for (var i = 4; i <= 1003; i++)
            results.Publish(Result(i.ToString(CultureInfo.InvariantCulture)));

        Assert.Equal(1000, results.Dropped);
        var warnings = logs.Lines.Where(line => line.Level == LogLevel.Warning).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Equal("The API results queue is full; 1 dropped so far", warnings[0].Text);
        Assert.Equal("The API results queue is full; 1000 dropped so far", warnings[1].Text);

        results.Publish(Result("1004"));
        Assert.Equal(1001, results.Dropped);
        Assert.Equal(2, logs.Lines.Count(line => line.Level == LogLevel.Warning));
        hold.Release();
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task TheDropWarningIsWrittenAfterTheLockIsReleased()
    {
        var logs = new BlockingLoggerFactory();
        using var results = new ApiResults(logs, maxResults: 2, maxBytes: 1024);
        var hold = new Hold();
        var observer = new CollectingObserver<IRequestResult<string>>(onNext: _ => hold.Wait());
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        results.Publish(Result("1"));
        await hold.Entered.OrHang("the blocked observer");
        results.Publish(Result("2"));
        results.Publish(Result("3"));

        var dropping = Task.Run(() => results.Publish(Result("4")));
        try
        {
            await logs.Entered.OrHang("the blocked logger");
            var next = Task.Run(() => results.Publish(Result("5")));
            await next.OrHang("a publish while the logger is blocked");
        }
        finally
        {
            logs.Release();
            hold.Release();
        }

        await dropping.OrHang("the publish that logged");
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
        logs.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task AnObserverThatBlocksDoesNotHoldTheApiCallAndItsPermitIsFree()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost, restConcurrencyLimit: 1);
        using var transport = RestTestSupport.Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var hold = new Hold();
        var observer = new CollectingObserver<IRequestResult<object>>(onNext: _ => hold.Wait());
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        await client.GetMatchSummaryAsync(new URN("od:match:1"), En, CancellationToken.None).OrHang("the call");
        await hold.Entered.OrHang("the blocked observer");
        Assert.Equal(RestTransport.ProducerPermits, transport.FreePermits(Pool.Producer));
        Assert.Equal(settings.Options.RestConcurrencyLimit, transport.FreePermits(Pool.Data));

        await client.GetMatchSummaryAsync(new URN("od:match:1"), En, CancellationToken.None).OrHang("the call");
        Assert.Equal(settings.Options.RestConcurrencyLimit, transport.FreePermits(Pool.Data));
        hold.Release();
        await observer.WaitForCountAsync(2).OrHang("the delivered results");
        Assert.Equal(2, observer.Count);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
        hold.AssertDidNotTimeOut();
    }

    [Fact]
    public async Task AnObserverThatCallsTheApiFromOnNextDoesNotDeadlock()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var match = new URN("od:match:1");
        var calls = 0;
        var observer = new CollectingObserver<IRequestResult<object>>(
            onNext: _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    client.GetFixture(match, En);
            });
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        await client.GetWhoAmIAsync(CancellationToken.None).OrHang("the call");
        await observer.WaitForCountAsync(2).OrHang("the result published from OnNext");

        Assert.Equal(2, observer.Count);
        Assert.Equal(RestTransport.ProducerPermits, transport.FreePermits(Pool.Producer));
        Assert.Equal(settings.Options.RestConcurrencyLimit, transport.FreePermits(Pool.Data));
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task SubscribeDisposeAndPublishFromManyThreadsLoseNothing()
    {
        using var results = new ApiResults(NullLoggerFactory.Instance, maxResults: 10_000, maxBytes: 64L * 1024 * 1024);
        var stable = new CollectingObserver<IRequestResult<string>>();
        var stableSubscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(stable);
        var expected = new ConcurrentDictionary<long, string>();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishers = new List<Task>();
        for (var thread = 0; thread < 4; thread++)
        {
            var id = thread;
            publishers.Add(Task.Run(() =>
            {
                start.Task.OrHang("the start").GetAwaiter().GetResult();
                for (var i = 0; i < 200; i++)
                {
                    var raw = id.ToString(CultureInfo.InvariantCulture) + ":" + i.ToString(CultureInfo.InvariantCulture);
                    var sequence = results.Publish(Result(raw));
                    Assert.True(expected.TryAdd(sequence, raw));
                }
            }, TestContext.Current.CancellationToken));
        }

        var churn = new List<Task>();
        for (var thread = 0; thread < 4; thread++)
        {
            churn.Add(Task.Run(() =>
            {
                start.Task.OrHang("the start").GetAwaiter().GetResult();
                for (var i = 0; i < 200; i++)
                {
                    var observer = new CollectingObserver<IRequestResult<string>>();
                    var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
                    subscription.Dispose();
                    subscription.Dispose();
                }
            }, TestContext.Current.CancellationToken));
        }

        start.TrySetResult();
        await Task.WhenAll(publishers).OrHang("the publishers");
        await Task.WhenAll(churn).OrHang("the subscribing and disposing threads");
        await stable.WaitForCountAsync(800).OrHang("the stable subscriber");

        var delivered = stable.Items.Select(item => item.RawData).ToArray();
        var ordered = expected.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
        Assert.Equal(800, delivered.Length);
        Assert.Equal(800, delivered.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ordered, delivered);
        Assert.Equal(0, results.Dropped);
        stableSubscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public void TheStreamIsCollectedAfterDisposeAndNoThreadIsLeft()
    {
        var weak = CreateSubscribePublishDispose();
        AssertCollected(weak, "the disposed stream");

        var withoutThread = CreateAndDisposeWithoutThread();
        AssertCollected(withoutThread, "the disposed stream without a thread");
    }

    private static ApiClient Client(RestTransport transport, FeedSettings settings, ApiResults results) =>
        new(new ApiReader(transport, settings, new LastSuccess()), settings, results);

    private static RequestResult<string> Result(
        string raw,
        int? bodyBytes = null,
        HttpStatusCode status = HttpStatusCode.OK,
        CultureInfo? culture = null)
        => RequestResult<string>.Success(
            raw,
            status,
            raw,
            culture,
            bodyBytes ?? Encoding.UTF8.GetByteCount(raw));

    private static RequestResult<object> EmptyResult(string raw = "", int bodyBytes = 0)
        => RequestResult<object>.Success(null, HttpStatusCode.OK, raw, null, bodyBytes);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeDisposeAndDropSubscription(ApiResults results)
    {
        var observer = new CollectingObserver<IRequestResult<string>>();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        subscription.Dispose();
        return new WeakReference(subscription);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (IDisposable Subscription, WeakReference Observer) SubscribeObserver(ApiResults results)
    {
        var observer = new CollectingObserver<IRequestResult<string>>();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        return (subscription, new WeakReference(observer));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Stream, IDisposable Subscription) CreateSubscribeDisposeAndHoldSubscription()
    {
        var results = new ApiResults(NullLoggerFactory.Instance);
        var observer = new CollectingObserver<IRequestResult<string>>();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        results.Publish(Result("one"));
        results.Dispose();
        results.Ended.OrHang("the stream end").GetAwaiter().GetResult();
        return (new WeakReference(results), subscription);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Stream, IDisposable Subscription) CreateDisposedSubscriptionAndDisposeStream()
    {
        var results = new ApiResults(NullLoggerFactory.Instance);
        var observer = new CollectingObserver<IRequestResult<string>>();
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        subscription.Dispose();
        results.Dispose();
        results.Ended.OrHang("the stream end").GetAwaiter().GetResult();
        return (new WeakReference(results), subscription);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateSubscribePublishDispose()
    {
        var results = new ApiResults(NullLoggerFactory.Instance);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new CallbackObserver<IRequestResult<string>>(_ => seen.TrySetResult());
        var subscription = results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        results.Publish(Result("one"));
        seen.Task.OrHang("the result").GetAwaiter().GetResult();
        results.Dispose();
        results.Ended.OrHang("the stream end").GetAwaiter().GetResult();
        subscription.Dispose();
        return new WeakReference(results);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposeWithoutThread()
    {
        var results = new ApiResults(NullLoggerFactory.Instance);
        results.Dispose();
        Assert.True(results.Ended.IsCompleted);
        return new WeakReference(results);
    }

    private static void AssertCollected(WeakReference weak, string what)
    {
        for (var i = 0; i < 50 && weak.IsAlive; i++)
        {
            GC.Collect();
            Task.Run(GC.WaitForPendingFinalizers).OrHang("the finalizers").GetAwaiter().GetResult();
            GC.Collect();
        }

        Assert.False(weak.IsAlive, what + " is collected");
    }

    private sealed class CollectingObserver<T> : IObserver<T>
    {
        private readonly object _lock = new();
        private readonly List<T> _items = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = new();
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<T>? _onNext;
        private readonly Action? _onCompleted;
        private int _completedCount;
        private int _errorCount;
        private int _lastThreadId;
        private int _completedThreadId;
        private bool _lastThreadIsBackground;
        private string? _lastThreadName;

        internal CollectingObserver(Action<T>? onNext = null, Action? onCompleted = null)
        {
            _onNext = onNext;
            _onCompleted = onCompleted;
        }

        internal T[] Items
        {
            get
            {
                lock (_lock)
                    return _items.ToArray();
            }
        }

        internal int Count
        {
            get
            {
                lock (_lock)
                    return _items.Count;
            }
        }

        internal int CompletedCount => Volatile.Read(ref _completedCount);

        internal int ErrorCount => Volatile.Read(ref _errorCount);

        internal int LastThreadId
        {
            get
            {
                lock (_lock)
                    return _lastThreadId;
            }
        }

        internal int CompletedThreadId
        {
            get
            {
                lock (_lock)
                    return _completedThreadId;
            }
        }

        internal bool LastThreadIsBackground
        {
            get
            {
                lock (_lock)
                    return _lastThreadIsBackground;
            }
        }

        internal string? LastThreadName
        {
            get
            {
                lock (_lock)
                    return _lastThreadName;
            }
        }

        internal Task WaitForCountAsync(int count)
        {
            lock (_lock)
            {
                if (_items.Count >= count)
                    return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
                return signal.Task;
            }
        }

        public void OnNext(T value)
        {
            lock (_lock)
            {
                _items.Add(value);
                _lastThreadId = Environment.CurrentManagedThreadId;
                _lastThreadIsBackground = Thread.CurrentThread.IsBackground;
                _lastThreadName = Thread.CurrentThread.Name;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Count <= _items.Count)
                    {
                        _waiters[i].Signal.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }

            _onNext?.Invoke(value);
        }

        public void OnError(Exception error) => Interlocked.Increment(ref _errorCount);

        public void OnCompleted()
        {
            lock (_lock)
            {
                _completedThreadId = Environment.CurrentManagedThreadId;
                Interlocked.Increment(ref _completedCount);
            }

            _completed.TrySetResult();
            _onCompleted?.Invoke();
        }
    }

    /// <summary>
    /// A wait of a logger or an observer. The stream swallows what one throws, so a wait that ran out
    /// is recorded here and the test asserts at its end that none did.
    /// </summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _timedOut;

        internal Task Entered => _entered.Task;

        internal void Enter() => _entered.TrySetResult();

        internal void Wait()
        {
            _entered.TrySetResult();
            try
            {
                _release.Task.OrHang("the release").GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                Volatile.Write(ref _timedOut, 1);
                throw;
            }
        }

        internal void Release() => _release.TrySetResult();

        internal void AssertDidNotTimeOut() =>
            Assert.False(Volatile.Read(ref _timedOut) != 0, "the wait of a logger or an observer ran out");
    }

    /// <summary>Holds the stream's thread in its first <c>OnNext</c> until it is released.</summary>
    private sealed class HeldObserver : IObserver<IRequestResult<string>>
    {
        private readonly Hold _hold = new();
        private readonly CollectingObserver<IRequestResult<string>> _collected;

        internal HeldObserver(Action? onNext = null) => _collected = new CollectingObserver<IRequestResult<string>>(
            onNext: _ =>
            {
                _hold.Enter();
                onNext?.Invoke();
                _hold.Wait();
            });

        internal Task Entered => _hold.Entered;

        internal IReadOnlyList<IRequestResult<string>> Items => _collected.Items;

        internal void Release() => _hold.Release();

        internal Task WaitForCountAsync(int count) => _collected.WaitForCountAsync(count);

        internal void AssertDidNotTimeOut() => _hold.AssertDidNotTimeOut();

        public void OnNext(IRequestResult<string> value) => _collected.OnNext(value);

        public void OnError(Exception error) => _collected.OnError(error);

        public void OnCompleted() => _collected.OnCompleted();
    }

    private sealed class CallbackObserver<T> : IObserver<T>
    {
        private readonly Action<T> _onNext;

        internal CallbackObserver(Action<T> onNext) => _onNext = onNext;

        public void OnNext(T value) => _onNext(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private sealed class ThrowingObserver<T> : IObserver<T>
    {
        private readonly Exception _nextFailure;
        private readonly Exception _completedFailure;
        private int _nextCalls;
        private int _completedCalls;
        private int _errorCalls;

        internal ThrowingObserver(Exception nextFailure, Exception completedFailure)
        {
            _nextFailure = nextFailure;
            _completedFailure = completedFailure;
        }

        internal int NextCalls => Volatile.Read(ref _nextCalls);

        internal int CompletedCalls => Volatile.Read(ref _completedCalls);

        internal int ErrorCalls => Volatile.Read(ref _errorCalls);

        public void OnNext(T value)
        {
            Interlocked.Increment(ref _nextCalls);
            throw _nextFailure;
        }

        public void OnError(Exception error) => Interlocked.Increment(ref _errorCalls);

        public void OnCompleted()
        {
            Interlocked.Increment(ref _completedCalls);
            throw _completedFailure;
        }
    }

    private sealed class BlockingLoggerFactory : ILoggerFactory
    {
        private readonly BlockingLogger _logger = new();

        internal Task Entered => _logger.Entered;

        internal void Release() => _logger.Release();

        internal void AssertDidNotTimeOut() => _logger.AssertDidNotTimeOut();

        public ILogger CreateLogger(string categoryName) => _logger;

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        private readonly ThrowingLogger _logger = new();

        internal int Calls => _logger.Calls;

        public ILogger CreateLogger(string categoryName) => _logger;

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingLogger : ILogger
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("the logger failed");
        }
    }

    private sealed class BlockingLogger : ILogger
    {
        private readonly Hold _hold = new();

        internal Task Entered => _hold.Entered;

        internal void Release() => _hold.Release();

        internal void AssertDidNotTimeOut() => _hold.AssertDidNotTimeOut();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;
            _hold.Wait();
        }
    }
}
