using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Getters;

/// <summary>
/// A read in several languages, on its own: what a cancelled caller does, the start and the order of
/// the reads, and the failures.
/// </summary>
public sealed class InLanguagesTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr");
    private static readonly CultureInfo[] EnDe = [En, De];
    private static readonly CultureInfo[] EnDeFr = [En, De, Fr];
    private static readonly CultureInfo[] EnOnly = [En];
    private static readonly string?[] EnDeNames = ["en", "de"];
    private static readonly string?[] EnDeFrNames = ["en", "de", "fr"];
    private static readonly string?[] OneName = ["one"];

    [Fact]
    public async Task AnInterruptedCallerStopsWaitingAtOnceKeepsTheInterruptAndFails()
    {
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new ConcurrentBag<CancellationToken>();
        var started = 0;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        async ValueTask<string?> Read(CultureInfo language)
        {
            tokens.Add(cancellation.Token);
            if (Interlocked.Increment(ref started) == 2)
                loading.TrySetResult();
            await never.Task.WaitAsync(cancellation.Token);
            return "loaded";
        }

        var call = InLanguages.AllAsync(EnDe, Read).AsTask();
        await WaitFor(loading.Task, call, "both languages loading");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(2, tokens.Count);
    }

    [Fact]
    public async Task AllLanguagesStartBeforeTheFirstEnds()
    {
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        async ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 3)
                allStarted.TrySetResult();
            await release.Task;
            return language.Name;
        }

        var call = InLanguages.AllAsync(EnDeFr, Read).AsTask();
        await WaitFor(allStarted.Task, call, "all languages started");
        release.TrySetResult();
        Assert.Equal(EnDeFrNames, await call.OrHang("the read"));
    }

    [Fact]
    public async Task TheResultsAreInTheOrderOfTheLanguages()
    {
        var gates = new Dictionary<CultureInfo, TaskCompletionSource<string?>>
        {
            [En] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [De] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [Fr] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 3)
                allStarted.TrySetResult();
            return new ValueTask<string?>(gates[language].Task);
        }

        var call = InLanguages.AllAsync(EnDeFr, Read).AsTask();
        await WaitFor(allStarted.Task, call, "all languages started");
        gates[Fr].SetResult("fr");
        gates[De].SetResult("de");
        gates[En].SetResult("en");
        Assert.Equal(EnDeFrNames, await call.OrHang("the read"));
    }

    [Fact]
    public async Task TheFirstFailureIsTheFirstFailedLanguageInOrderNotInTime()
    {
        var first = new InvalidOperationException("en failed");
        var second = new InvalidOperationException("de failed");
        var gates = new Dictionary<CultureInfo, TaskCompletionSource<string?>>
        {
            [En] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [De] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [Fr] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 3)
                allStarted.TrySetResult();
            return new ValueTask<string?>(gates[language].Task);
        }

        var call = InLanguages.AllAsync(EnDeFr, Read).AsTask();
        await WaitFor(allStarted.Task, call, "all languages started");
        gates[De].SetException(second);
        gates[En].SetException(first);
        gates[Fr].SetResult("fr");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => call.OrHang("the read"));
        Assert.Same(first, thrown);
    }

    [Fact]
    public async Task TheSecondFailureIsObservedAndItsTaskAwaited()
    {
        var first = new InvalidOperationException("en failed");
        var second = new InvalidOperationException("de failed");
        var en = new ManualStringSource();
        var de = new ManualStringSource();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 2)
                allStarted.TrySetResult();
            return language.Equals(En) ? en.ValueTask : de.ValueTask;
        }

        var call = InLanguages.AllAsync(EnDe, Read).AsTask();
        await WaitFor(allStarted.Task, call, "both languages started");
        en.SetException(first);
        await WaitFor(de.Awaited, call, "the second read awaited");
        de.SetException(second);
        await de.Observed.OrHang("the second failure observed");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => call.OrHang("the read"));
        Assert.Same(first, thrown);
    }

    [Fact]
    public async Task ThatTheCallerCancelledOrTheClientIsClosedComesBeforeAnotherLanguagesFailure()
    {
        var api = new InvalidOperationException("en failed");
        foreach (Exception passing in new Exception[]
                 {
                     new OperationCanceledException("cancelled"), new ObjectDisposedException("the client"),
                 })
        {
            foreach (var languages in new CultureInfo[][] { [En, De], [De, En], [En, De, Fr] })
            {
                var call = InLanguages.AllAsync(
                    languages,
                    language => language.Equals(De)
                        ? ValueTask.FromException<string?>(passing)
                        : ValueTask.FromException<string?>(api));
                var thrown = await Assert.ThrowsAnyAsync<Exception>(() => call.AsTask());
                Assert.Same(passing, thrown);
            }
        }
    }

    [Fact]
    public async Task AllCompletedGivesASynchronousResult()
    {
        var result = InLanguages.AllAsync(EnDe, language => new ValueTask<string?>(language.Name));
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(EnDeNames, await result);
        var single = InLanguages.AllAsync(EnOnly, _ => new ValueTask<string?>("one"));
        Assert.True(single.IsCompletedSuccessfully);
        Assert.Equal(OneName, await single);
    }

    /// <summary>
    /// Waits for <paramref name="signal"/> while <paramref name="call"/> runs; a call that ends first
    /// fails the test with its failure rather than waiting for a signal that cannot come.
    /// </summary>
    private static async Task WaitFor(Task signal, Task call, string what)
    {
        var first = await Task.WhenAny(signal, call).OrHang(what);
        if (first == call)
        {
            await call;
            Assert.Fail("the call ended before " + what);
        }

        await signal.OrHang(what);
    }

    [Fact]
    public async Task CompletedFailuresAreInLanguageOrder()
    {
        var first = new InvalidOperationException("en failed");
        var second = new InvalidOperationException("de failed");
        var call = InLanguages.AllAsync(
            EnDe,
            language => language.Equals(En)
                ? ValueTask.FromException<string?>(first)
                : ValueTask.FromException<string?>(second));
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => call.AsTask());
        Assert.Same(first, thrown);
    }

    [Fact]
    public async Task AReaderThatThrowsBeforeReturningItsTaskIsAwaitedWithTheOthers()
    {
        var failure = new InvalidOperationException("de threw");
        var en = new ManualStringSource();
        var fr = new ManualStringSource();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 3)
                allStarted.TrySetResult();
            if (language.Equals(De))
                throw failure;
            return language.Equals(En) ? en.ValueTask : fr.ValueTask;
        }

        var call = InLanguages.AllAsync(EnDeFr, Read).AsTask();
        await WaitFor(allStarted.Task, call, "all languages started");
        await WaitFor(en.Awaited, call, "the English read awaited");
        Assert.False(call.IsCompleted);
        en.SetResult("en");
        await WaitFor(fr.Awaited, call, "the French read awaited");
        Assert.False(call.IsCompleted);
        fr.SetResult("fr");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => call.OrHang("the read"));
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task ACancellationInALaterLanguageWinsOverAReaderThatThrowsBeforeReturningItsTask()
    {
        var failure = new InvalidOperationException("de threw");
        var cancelled = new OperationCanceledException("fr cancelled");
        var en = new ManualStringSource();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        ValueTask<string?> Read(CultureInfo language)
        {
            if (Interlocked.Increment(ref started) == 3)
                allStarted.TrySetResult();
            if (language.Equals(De))
                throw failure;
            if (language.Equals(Fr))
                return ValueTask.FromException<string?>(cancelled);
            return en.ValueTask;
        }

        var call = InLanguages.AllAsync(EnDeFr, Read).AsTask();
        await WaitFor(allStarted.Task, call, "all languages started");
        await WaitFor(en.Awaited, call, "the English read awaited");
        Assert.False(call.IsCompleted);
        en.SetResult("en");
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.OrHang("the read"));
        Assert.Same(cancelled, thrown);
    }
}
