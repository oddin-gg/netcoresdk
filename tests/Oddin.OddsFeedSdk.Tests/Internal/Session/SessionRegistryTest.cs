using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

public class SessionRegistryTest
{
    private const string NoSessions = "Feed created without sessions";
    private const string AlreadyOpen = "Open cannot be called when the feed is already opened!";
    private const string AllAlone =
        "AllMessages interest can be used only if it's there is a single session created!";
    private const string FeedOpen = "Cannot create a session in an already opened feed!";

    private readonly SessionRegistry _registry = new(new FakeFeed(), NullLogger.Instance);

    [Fact]
    public void ARefusedOpenWithoutSessionsChangesNothingAndCanBeRepeated()
    {
        for (int i = 0; i < 2; i++)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => _registry.Open());
            Assert.Equal(NoSessions, exception.Message);
            Assert.False(_registry.IsOpen);
            Assert.Null(_registry.Session(1));
        }

        _registry.CreateBuilder().SetMessageInterest(MessageInterest.AllMessages).Build();
        Assert.Single(_registry.Open());
        Assert.True(_registry.IsOpen);
    }

    [Fact]
    public void ARefusedOpenOfInterestsThatDoNotCombineChangesNothingAndCanBeRepeated()
    {
        _registry.CreateBuilder().SetMessageInterest(MessageInterest.AllMessages).Build();
        _registry.CreateBuilder().SetMessageInterest(MessageInterest.LiveMessagesOnly).Build();

        for (int i = 0; i < 2; i++)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => _registry.Open());
            Assert.Equal(AllAlone, exception.Message);
            Assert.False(_registry.IsOpen);
            Assert.Null(_registry.Session(1));
            Assert.Null(_registry.Session(2));
        }

        // the registry is as it was: a session can still be built, and the open tried again
        IOddsFeedSession third = _registry.CreateBuilder()
            .SetMessageInterest(MessageInterest.PrematchMessagesOnly)
            .Build();
        Assert.Equal(3, Assert.IsType<OddsFeedSession>(third).Id);
        var again = Assert.Throws<InvalidOperationException>(() => _registry.Open());
        Assert.Equal(AllAlone, again.Message);
        Assert.False(_registry.IsOpen);
    }

    [Fact]
    public void ASecondOpenThrowsTheAlreadyOpenedMessage()
    {
        _registry.CreateBuilder().SetMessageInterest(MessageInterest.AllMessages).Build();
        _registry.Open();

        var exception = Assert.Throws<InvalidOperationException>(() => _registry.Open());
        Assert.Equal(AlreadyOpen, exception.Message);
        Assert.True(_registry.IsOpen);
    }

    /// <summary>
    ///     The build and the open take the registry's one lock: the build registers the session before the open, or
    ///     the open takes the sessions and the build is refused. Nothing else can happen.
    /// </summary>
    [Fact]
    public void ABuildOnOneThreadAgainstAnOpenOnAnotherEndsInExactlyOneOfTheTwoOutcomes()
    {
        // held by signals: the open first, then the build
        var openFirst = new SessionRegistry(new FakeFeed(), NullLogger.Instance);
        openFirst.CreateBuilder().SetMessageInterest(MessageInterest.HighPriorityMessages).Build();
        var openFirstBuilder = openFirst.CreateBuilder().SetMessageInterest(MessageInterest.LowPriorityMessages);
        using (var openMayGo = new ManualResetEventSlim(false))
        using (var openDone = new ManualResetEventSlim(false))
        using (var buildMayGo = new ManualResetEventSlim(false))
        {
            IReadOnlyList<OddsFeedSession>? opened = null;
            Exception? openError = null;
            Exception? buildError = null;
            var openThread = new Thread(() =>
            {
                openMayGo.Wait();
                try
                {
                    opened = openFirst.Open();
                }
                catch (Exception exception)
                {
                    openError = exception;
                }
                finally
                {
                    openDone.Set();
                }
            });
            var buildThread = new Thread(() =>
            {
                buildMayGo.Wait();
                try
                {
                    openFirstBuilder.Build();
                }
                catch (Exception exception)
                {
                    buildError = exception;
                }
            });
            openThread.Start();
            buildThread.Start();
            openMayGo.Set();
            openDone.Wait(TestContext.Current.CancellationToken);
            buildMayGo.Set();
            openThread.Join();
            buildThread.Join();

            Assert.Null(openError);
            Assert.Single(opened!);
            Assert.Equal(FeedOpen, Assert.IsType<InvalidOperationException>(buildError).Message);
        }

        // held by signals: the build first, then the open
        var buildFirst = new SessionRegistry(new FakeFeed(), NullLogger.Instance);
        buildFirst.CreateBuilder().SetMessageInterest(MessageInterest.HighPriorityMessages).Build();
        var buildFirstBuilder = buildFirst.CreateBuilder().SetMessageInterest(MessageInterest.LowPriorityMessages);
        using (var buildMayGo = new ManualResetEventSlim(false))
        using (var buildDone = new ManualResetEventSlim(false))
        using (var openMayGo = new ManualResetEventSlim(false))
        {
            IReadOnlyList<OddsFeedSession>? opened = null;
            Exception? openError = null;
            IOddsFeedSession? built = null;
            Exception? buildError = null;
            var buildThread = new Thread(() =>
            {
                buildMayGo.Wait();
                try
                {
                    built = buildFirstBuilder.Build();
                }
                catch (Exception exception)
                {
                    buildError = exception;
                }
                finally
                {
                    buildDone.Set();
                }
            });
            var openThread = new Thread(() =>
            {
                openMayGo.Wait();
                try
                {
                    opened = buildFirst.Open();
                }
                catch (Exception exception)
                {
                    openError = exception;
                }
            });
            buildThread.Start();
            openThread.Start();
            buildMayGo.Set();
            buildDone.Wait(TestContext.Current.CancellationToken);
            openMayGo.Set();
            buildThread.Join();
            openThread.Join();

            Assert.Null(buildError);
            Assert.Null(openError);
            Assert.Equal(2, opened!.Count);
            Assert.Same(built, opened[1]);
            Assert.True(buildFirst.IsOpen);
        }
    }

    /// <summary>
    ///     The two at the same moment, many times: a build that returns a session has it in the open. A check of
    ///     the open made before the lock of the registration would let a session through that the open never took.
    /// </summary>
    [Fact]
    public async Task ABuildAtTheMomentOfTheOpenIsInTheOpenOrRefused()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        const int Rounds = 20_000;
        var registries = new SessionRegistry[Rounds];
        var builders = new ISessionBuilder[Rounds];
        for (int i = 0; i < Rounds; i++)
        {
            registries[i] = new SessionRegistry(new FakeFeed(), NullLogger.Instance);
            registries[i].CreateBuilder().SetMessageInterest(MessageInterest.HighPriorityMessages).Build();
            builders[i] = registries[i].CreateBuilder().SetMessageInterest(MessageInterest.LowPriorityMessages);
        }

        using var together = new Barrier(2);
        var opened = new IReadOnlyList<OddsFeedSession>[Rounds];
        var built = new IOddsFeedSession?[Rounds];
        Task opens = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    for (int i = 0; i < Rounds; i++)
                    {
                        together.SignalAndWait(cancellation);
                        opened[i] = registries[i].Open();
                    }
                }
                finally
                {
                    // one side that fails must not leave the other waiting for it
                    together.RemoveParticipant();
                }
            },
            cancellation,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Task builds = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    for (int i = 0; i < Rounds; i++)
                    {
                        together.SignalAndWait(cancellation);
                        try
                        {
                            built[i] = builders[i].Build();
                        }
                        catch (InvalidOperationException refused)
                        {
                            Assert.Equal(FeedOpen, refused.Message);
                        }
                    }
                }
                finally
                {
                    together.RemoveParticipant();
                }
            },
            cancellation,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await Task.WhenAll(opens, builds);

        for (int i = 0; i < Rounds; i++)
        {
            Assert.Equal(built[i] is null ? 1 : 2, opened[i].Count);
        }
    }
}
