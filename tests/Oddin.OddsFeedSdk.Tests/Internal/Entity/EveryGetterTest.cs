#pragma warning disable CA1861, VSTHRD002 // constant items, and reads that block as a caller's would
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>Every getter of the entity views when something goes wrong beside it: a cancellation, a failure, a close, a clear.</summary>
public sealed class EveryGetterTest
{
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN SportOne = new("od:sport:1");

    private static readonly IReadOnlyList<NeverLoad> NeverLoads =
    [
        new("Match", "Id", "the id the view was built with"),
        new("Match", "RefId", "always null"),
        new("Match", "Status", "builds a status view; its own getters load"),
        new("Match", "Fixture", "builds a fixture view; its own getters load"),
        new("Fixture", "Id", "the id the view was built with"),
        new("Tournament", "Id", "the id the view was built with"),
        new("Tournament", "RefId", "always null"),
        new("Competitor", "Id", "the id the view was built with"),
        new("Competitor", "RefId", "always null"),
        new("Competitor", "ShortName", "always null"),
        new("Player", "Id", "the id the view was built with"),
        new("Sport", "Id", "the id the view was built with"),
        new("Sport", "RefId", "always null"),
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- Failure: every getter, unknown id / closed / cancelled ----

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task EveryGetterOfAnIdTheApiDoesNotKnowFailsAsTheStrategySays(ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.RespondWith(_ => new Reply(404, Fixtures.Read("rest/error/not_found.xml")));
        var wrong = new List<string>();
        var members = SyncMembers(world.Entities(strategy), [En, De]).ToArray();
        Assert.True(members.Length >= 45, "the sweep reads " + members.Length + " members");
        foreach (var (key, call) in members)
        {
            Exception? failure = await OnItsOwnThread(call).OrHang(key);
            bool expected = strategy == ExceptionHandlingStrategy.CATCH
                ? failure is null
                : failure is ItemNotFoundException { InnerException: CommunicationException };
            if (!expected)
            {
                wrong.Add(key + ": " + (failure?.GetType().Name ?? "answered") + " " + failure?.InnerException?.GetType().Name);
            }
        }

        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW, 1)]
    [InlineData(ExceptionHandlingStrategy.CATCH, 16)]
    public async Task AFeedClosedDuringOrBeforeAnyGetterPassesObjectDisposed(
        ExceptionHandlingStrategy strategy, int limit)
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.RespondWith(_ => new Reply(200, string.Empty).NeverComes());
        var entities = world.Entities(strategy, limit);
        var running = AsyncMembers(entities, [En, De]).Select(m => (m.Key, Task: m.Call(Token))).ToArray();
        await world.Api.AwaitRequestAsync("GET", ProfileEn).OrHang("a load under way");

        world.CloseClient();

        var wrong = new List<string>();
        foreach (var (key, task) in running)
        {
            Exception? failure = await Record.ExceptionAsync(() => task.OrHang(key));
            if (failure is not ObjectDisposedException)
            {
                wrong.Add("during " + key + ": " + (failure?.GetType().Name ?? "answered"));
            }
        }

        foreach (var (key, call) in SyncMembers(entities, [En, De]))
        {
            Exception? failure = await OnItsOwnThread(call).OrHang(key);
            if (failure is not ObjectDisposedException)
            {
                wrong.Add("after " + key + ": " + (failure?.GetType().Name ?? "answered"));
            }
        }

        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW, 1)]
    [InlineData(ExceptionHandlingStrategy.CATCH, 2)]
    public async Task EveryGetterPassesItsCallersCancellationBeforeAndDuringALoad(
        ExceptionHandlingStrategy strategy, int limit)
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.RespondWith(_ => new Reply(200, string.Empty).NeverComes());
        var entities = world.Entities(strategy, limit);
        var wrong = new List<string>();
        var members = AsyncMembers(entities, [En, De, Fr]).ToArray();
        Assert.True(members.Length >= 55, "the sweep reads " + members.Length + " members");
        foreach (var (key, call) in members)
        {
            using var during = new CancellationTokenSource();
            var task = call(during.Token);
            await during.CancelAsync();
            var failure = await Record.ExceptionAsync(() => task.OrHang(key));
            if (failure is not OperationCanceledException)
            {
                wrong.Add("during " + key + ": " + (failure?.GetType().Name ?? "answered"));
            }

            failure = await Record.ExceptionAsync(() => call(during.Token).OrHang(key));
            if (failure is not OperationCanceledException)
            {
                wrong.Add("before " + key + ": " + (failure?.GetType().Name ?? "answered"));
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public async Task ACancellationRightAfterTheLastLoadGivesTheAnswerOrTheCancellationAndNothingElse()
    {
        var fanOut = new FanOut(2);
        for (var round = 0; round < 500; round++)
        {
            using var caller = new CancellationTokenSource();
            var gates = new[] { new TaskCompletionSource<int>(), new TaskCompletionSource<int>() };
            var whole = fanOut.EachAsync(new[] { 0, 1 }, (i, _) => new ValueTask<int>(gates[i].Task), caller.Token).AsTask();
            gates[0].SetResult(0);
            var last = Task.Run(() => gates[1].SetResult(1), Token);
            var cancel = Task.Run(caller.Cancel, Token);
            await Task.WhenAll(last, cancel);
            var failure = await Record.ExceptionAsync(() => whole.OrHang("the fan-out"));
            Assert.True(failure is null or OperationCanceledException, failure?.ToString());
        }
    }

    [Fact]
    public async Task ACallerThatLeavesAndLoadsThatFailAfterwardsLeaveNoUnobservedTask()
    {
        var mine = new ConcurrentQueue<Exception>();
        void Seen(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains("198314", StringComparison.Ordinal))
            {
                mine.Enqueue(e.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += Seen;
        try
        {
            await LeaveAndFail();
            for (var i = 0; i < 3; i++)
            {
#pragma warning disable S1215
                GC.Collect();
                GC.WaitForPendingFinalizers();
#pragma warning restore S1215
            }

            Assert.Empty(mine);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Seen;
        }

        static async Task LeaveAndFail()
        {
            await using var world = await EntityWorld.StartAsync();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gone = new Reply(404, Fixtures.Read("rest/error/not_found.xml")).After(release.Task);
            world.Api.RespondWith(_ => gone);
            var view = (IAsyncMatch)world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]);
            using var caller = new CancellationTokenSource();
            var task = view.GetScheduledTimeAsync(caller.Token);
            await world.Api.AwaitRequestsAsync("GET", SummaryPath("en"), 1).OrHang("the summary");
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.OrHang("the getter"));
            release.SetResult();
            // a second reader waits for the same flight, or starts one: it sees the failure
            await Assert.ThrowsAsync<ItemNotFoundException>(
                () => view.GetScheduledTimeAsync(Token).OrHang("the second reader"));
        }
    }

    // ---- Shared loads live on ----

    [Fact]
    public async Task ACancelledReaderDoesNotCancelTheLoadAnotherWaitsForAndItIsCached()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(ProfileEn, new Reply(200, Profile).After(release.Task));
        world.Api.Respond(ProfileDe, new Reply(200, German(Profile)).After(release.Task));
        var view = (IAsyncCompetitor)world.Entities(ExceptionHandlingStrategy.THROW, 2).Competitor(Competitor, [En, De]);
        using var caller = new CancellationTokenSource();
        var leaving = view.GetNamesAsync(caller.Token);
        var staying = view.GetNamesAsync(Token);
        await world.Api.AwaitRequestAsync("GET", ProfileDe).OrHang("the German profile");
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.OrHang("the leaving reader"));
        release.SetResult();
        var names = await staying.OrHang("the staying reader");
        Assert.Equal("Mannschaft Alpha", names[De]);
        Assert.True(view.GetNamesAsync(Token).IsCompletedSuccessfully);
        Assert.Single(world.Requests("GET", ProfileEn));
        Assert.Single(world.Requests("GET", ProfileDe));
    }

    // ---- Warm is free ----

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task EveryWarmGetterCompletesOnTheCallersThread(int limit)
    {
        await using var world = await EntityWorld.WarmAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW, limit);
        var members = AsyncMembers(entities, [En, De]).ToArray();
        foreach (var (key, call) in members)
        {
            await call(Token).OrHang("priming " + key);
        }

        var cold = members.Where(m => !m.Call(Token).IsCompletedSuccessfully).Select(m => m.Key).ToArray();

        Assert.Empty(cold);
    }

    // ---- Ends: one-thread context, every getter over two languages ----

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task EveryColdGetterOverTwoLanguagesEndsUnderAContextThatNeverRuns(int limit)
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW, limit);
        var context = new NeverRunsContext();
        foreach (var (key, call) in SyncMembers(entities, [En, De]))
        {
            world.Matches.Clear();
            world.Profiles.Clear();
            Exception? failure = await OnItsOwnThread(call, context).OrHang(key);
            Assert.True(failure is null, key + ": " + failure);
        }

        Assert.Equal(0, context.Posts);
    }

    [Fact]
    public async Task AGetterCalledFromAContinuationOfItsOwnLoadEnds()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = world.Entities(ExceptionHandlingStrategy.THROW, 1).Competitor(Competitor, [En, De]);
        var async = (IAsyncCompetitor)view;

        // after a failure of its own load
        world.Api.Respond(
            ProfileEn,
            new Reply(404, Fixtures.Read("rest/error/not_found.xml")),
            new Reply(200, Profile).After(release.Task),
            new Reply(200, Profile));
        var afterFailure = async.GetNameAsync(En, Token).ContinueWith(
            _ =>
            {
                release.TrySetResult();
                return view.GetName(En);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        Assert.Equal("Team Alpha", await afterFailure.OrHang("the getter after its failure"));

        // inside its caller's Cancel
        world.Profiles.Clear();
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(ProfileEn, new Reply(200, Profile).After(again.Task));
        using var caller = new CancellationTokenSource();
        var inCancel = async.GetNamesAsync(caller.Token).ContinueWith(
            _ =>
            {
                again.TrySetResult();
                return view.GetName(En);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var cancel = Task.Run(caller.Cancel, Token);
        Assert.Equal("Team Alpha", await inCancel.OrHang("the getter inside Cancel"));
        await cancel.OrHang("the Cancel");
    }

    [Fact]
    public async Task ManyThreadsReadOneColdEntityWithOneRequestPerLanguage()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(ProfileEn, new Reply(200, Profile).After(release.Task));
        world.Api.Respond(ProfileDe, new Reply(200, German(Profile)).After(release.Task));
        var entities = world.Entities(ExceptionHandlingStrategy.THROW, 2);
        var readers = Enumerable.Range(0, 24)
            .Select(_ => Task.Factory.StartNew(
                () => entities.Competitor(Competitor, [En, De]).Names[De],
                Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();
        await world.Api.AwaitRequestAsync("GET", ProfileDe).OrHang("the German profile");
        release.SetResult();
        var names = await Task.WhenAll(readers).OrHang("the readers");
        Assert.All(names, n => Assert.Equal("Mannschaft Alpha", n));
        Assert.Single(world.Requests("GET", ProfileEn));
        Assert.Single(world.Requests("GET", ProfileDe));
    }

    // ---- Limits ----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public async Task AGetterOfThreeLanguagesEndsWithAtMostTheLimitInFlight(int limit)
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Reply(200, Fixtures.Read("rest/player/player_profile.xml")).After(release.Task);
        world.Api.Respond(PlayerEn, slow);
        var view = (IAsyncPlayer)world.Entities(ExceptionHandlingStrategy.THROW, limit).Player(Player, [En, De, Fr]);
        var names = view.GetNamesAsync(Token);
        await world.Api.AwaitRequestAsync("GET", PlayerEn).OrHang("the English player");
        if (limit == 2)
        {
            await world.Api.AwaitRequestAsync("GET", PlayerFr).OrHang("the French player, beside the slow one");
        }

        release.SetResult();
        Assert.Equal(3, (await names.OrHang("the names")).Count);
        Assert.InRange(world.Api.MostInFlight, 1, limit);
    }

    [Fact]
    public async Task AGetterOfTwoLanguagesBehindTheOnlyRestPermitEndsByItsBound()
    {
        await using var api = await FakeRestServer.StartAsync();
        var time = new FakeTime();
        var clock = FeedClock.Following(time);
        var budget = EntityWorld.Timeout;
        var settings = RestTestSupport.Settings(api.ApiHost, budget, restConcurrencyLimit: 1);
        using var transport = RestTestSupport.Transport(settings, clock);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = new ApiClient(new ApiReader(transport, settings, new LastSuccess()), settings, results);
        var profiles = new ProfileCaches(client, CacheSizes.Defaults, budget, clock);
        var sideLoads = new SideLoads(10, 1, budget, clock);
        try
        {
            var matches = new MatchCaches(
                client, profiles, sideLoads, CacheSizes.Defaults, En, budget, clock, NullLoggerFactory.Instance);
            var entities = new Entities(
                matches,
                profiles,
                new NoStatuses(),
                new Strategy(ExceptionHandlingStrategy.THROW, NullLogger.Instance),
                16);
            api.RespondWith(_ => new Reply(200, string.Empty).NeverComes());
            var holder = ((IAsyncPlayer)entities.Player(Player, [En])).GetNameAsync(En, Token);
            await api.AwaitRequestAsync("GET", PlayerEn).OrHang("the request that holds the permit");
            var view = (IAsyncCompetitor)entities.Competitor(Competitor, [En, De]);
            var names = view.GetNamesAsync(Token);
            Assert.False(names.IsCompleted);

            time.Advance(budget + FeedOptionDefaults.LoadMargin);

            await Assert.ThrowsAsync<ItemNotFoundException>(() => names.OrHang("the getter behind the permit"));
            await Assert.ThrowsAsync<ItemNotFoundException>(() => holder.OrHang("the holder"));
        }
        finally
        {
            sideLoads.Close();
        }
    }

    // ---- Lists of members ----

    [Fact]
    public async Task AFullWarmUpQueueLeavesTheListWholeAndNoMemberMarked()
    {
        await using var world = await EntityWorld.WithSideLoadsAsync(1, 1);
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(TournamentEn, 200, TournamentListing(5));
        Assert.True(world.SideLoads.Offer(async (_, _) =>
        {
            busy.SetResult();
            await block.Task.ConfigureAwait(false);
        }));
        await busy.Task.OrHang("the worker to be busy");
        var view = (IAsyncTournament)world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);

        var list = await view.GetCompetitorsAsync(Token).OrHang("the list");
        Assert.Equal(5, list!.Count());
        block.SetResult();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileUrl(1)).OrHang("the first warm-up");
        await view.GetCompetitorsAsync(Token).OrHang("the list again");
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileUrl(2)).OrHang("the dropped member, queued again");

        world.SideLoads.Close();
        Assert.Equal(5, (await view.GetCompetitorsAsync(Token).OrHang("the list, side-loads closed"))!.Count());
    }

    // ---- A match cleared between the steps of one getter ----

    [Fact]
    public async Task AMatchClearedUnderAGetterIsLoadedOnceMoreAndASecondClearMakesItNotFound()
    {
        await using var world = await EntityWorld.StartAsync();
        var summary = Fixtures.Read("rest/match_summary/match_summary.xml");
        var gates = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        world.Api.Respond(SummaryPath("en"), gates.Select(g => new Reply(200, summary).After(g.Task)).ToArray());
        var view = (IAsyncMatch)world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);

        var once = view.GetNameAsync(En, Token);
        await world.Api.AwaitRequestsAsync("GET", SummaryPath("en"), 1).OrHang("the first try");
        world.Matches.Clear(Match);
        gates[0].SetResult();
        await world.Api.AwaitRequestsAsync("GET", SummaryPath("en"), 2).OrHang("the second try");
        gates[1].SetResult();
        Assert.Equal("Team Alpha vs Team Beta", await once.OrHang("cleared once"));

        world.Matches.Clear(Match);
        var twice = view.GetNameAsync(En, Token);
        await world.Api.AwaitRequestsAsync("GET", SummaryPath("en"), 3).OrHang("the first try");
        world.Matches.Clear(Match);
        gates[2].SetResult();
        await world.Api.AwaitRequestsAsync("GET", SummaryPath("en"), 4).OrHang("the second try");
        world.Matches.Clear(Match);
        gates[3].SetResult();
        // current behaviour, not a promise: no failure of the API's, no cause
        var failure = await Assert.ThrowsAsync<ItemNotFoundException>(() => twice.OrHang("cleared twice"));
        Assert.Null(failure.InnerException);
    }

    // ---- Own copies ----

    [Fact]
    public async Task WritingIntoWhatAGetterReturnedChangesNothingTheSdkHolds()
    {
        await using var world = await EntityWorld.WarmAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var match = entities.Match(Match, [En]);
        var competitor = entities.Competitor(Competitor, [En, De]);

        static string Snapshot(IMatch match, ICompetitor competitor) => string.Join(
            "|",
            match.Status.PeriodScores!.Count(),
            match.Fixture.TvChannels!.Count(),
            match.Fixture.ExtraInfo.Count,
            match.ExtraInfo?.Count,
            competitor.Names.Count,
            competitor.GetPlayers().Count(),
            competitor.GetSports()?.Count(),
            match.Competitors.Count());

        var before = await Task.Run(() => Snapshot(match, competitor), Token).OrHang("the first read");
        await Task.Run(
            () =>
            {
                Spoil(match.Status.PeriodScores!);
                Spoil(match.Fixture.TvChannels!);
                Spoil(match.Fixture.ExtraInfo);
                Spoil(match.ExtraInfo);
                Spoil(competitor.Names);
                Spoil(competitor.GetPlayers());
                Spoil(competitor.GetSports());
                Spoil(match.Competitors);
            },
            Token).OrHang("the writes");
        var after = await Task.Run(() => Snapshot(match, competitor), Token).OrHang("the second read");

        Assert.Equal(before, after);

        static void Spoil(object? value)
        {
            switch (value)
            {
                case IDictionary<string, string> text:
                    Try(text.Clear);
                    break;
                case IDictionary<CultureInfo, string> names:
                    Try(names.Clear);
                    break;
                case System.Collections.IList list:
                    Try(list.Clear);
                    break;
                case null:
                    break;
                default:
                    break;
            }
        }

        static void Try(Action write)
        {
            try
            {
                write();
            }
            catch (NotSupportedException)
            {
                // read only is as good as a copy
            }
        }
    }

    // ---- The sweep includes the status of a match status ----

    [Fact]
    public async Task TheSweepReadsTheStatusOfAMatchStatusAndSkipsOnlyTheMatchsOwnStatus()
    {
        await using var world = await EntityWorld.StartAsync();
        var keys = SyncMembers(world.Entities(ExceptionHandlingStrategy.THROW), [En])
            .Select(member => member.Key)
            .ToArray();
        Assert.Contains("MatchStatus.Status", keys);
        Assert.DoesNotContain("Match.Status", keys);
    }

    // ---- A handler that reads a cold match ----

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task AHandlerReadsAColdMatchItsMembersAndItsTournamentsSport(int limit)
    {
        await using var world = await EntityWorld.WarmAsync();
        await using var dispatch = new SessionDispatchWorld(entities: world);
        dispatch.Matches!.Clear();
        var entities = new Entities(
            dispatch.Matches,
            world.Profiles,
            world.Statuses,
            new Strategy(ExceptionHandlingStrategy.CATCH, NullLogger.Instance),
            limit);
        dispatch.EventFactory = (id, sport, _) => entities.Match(id, sport, [En, De]);
        SessionDispatcher dispatcher = dispatch.Dispatcher(MessageInterest.AllMessages);
        var read = new List<string>();
        dispatch.Listener.OnOdds = message =>
        {
            var match = (IMatch)message.Event;
            foreach (var competitor in match.Competitors)
            {
                read.Add("competitor " + competitor.Names.Count);
                foreach (var player in competitor.GetPlayers())
                {
                    read.Add("player " + ((IAsyncPlayer)player).GetNamesAsync().GetAwaiter().GetResult().Count);
                }
            }

            var tournament = (IAsyncTournament)match.Tournament!;
            var sport = tournament.GetSportAsync().GetAwaiter().GetResult();
            read.Add("sport " + (sport is null ? "none" : ((IAsyncSport)sport).GetNamesAsync().GetAwaiter().GetResult().Count.ToString(CultureInfo.InvariantCulture)));
        };
        string xml = SessionDispatchWorld.WithStatusAt("4", dispatch.Clock.WallMillis());
        await Task.Run(() => dispatch.Handle(dispatcher, xml), Token).OrHang("the handler");

        Assert.False(dispatch.HasFailure);
        Assert.Contains("competitor 2", read);
        Assert.Contains("player 2", read);
        Assert.Contains("sport 2", read);
    }

    // ---- helpers ----

    private static string SummaryPath(string locale) => $"/v1/sports/{locale}/sport_events/od:match:198314/summary";

    private static IEnumerable<(string Name, Type Contract, Type Async, object View)> Views(
        Entities entities, IReadOnlyList<CultureInfo> locales)
    {
        var match = entities.Match(Match, locales);
        yield return ("Match", typeof(IMatch), typeof(IAsyncMatch), match);
        yield return ("MatchStatus", typeof(IMatchStatus), typeof(IAsyncMatchStatus), match.Status);
        yield return ("Fixture", typeof(IFixture), typeof(IAsyncFixture), match.Fixture);
        yield return ("Tournament", typeof(ITournament), typeof(IAsyncTournament), entities.Tournament(Tournament, null, locales));
        yield return ("Competitor", typeof(ICompetitor), typeof(IAsyncCompetitor), entities.Competitor(Competitor, locales));
        yield return ("Player", typeof(IPlayer), typeof(IAsyncPlayer), entities.Player(Player, locales));
        yield return ("Sport", typeof(ISport), typeof(IAsyncSport), entities.Sport(SportOne, locales));
    }

    private static IEnumerable<(string Key, Action Call)> SyncMembers(Entities entities, IReadOnlyList<CultureInfo> locales)
    {
        foreach (var (name, contract, _, view) in Views(entities, locales))
        {
            var types = new[] { contract }.Concat(contract.GetInterfaces()).Where(t => t.Namespace == contract.Namespace);
            foreach (Type type in types)
            {
                foreach (PropertyInfo property in type.GetProperties())
                {
                    if (!NeverLoads.Any(never => never.View == name && never.Name == property.Name))
                    {
                        yield return (name + "." + property.Name,
                            () => property.GetValue(view, BindingFlags.DoNotWrapExceptions, null, null, null));
                    }
                }

                foreach (MethodInfo method in type.GetMethods())
                {
                    if (method.IsSpecialName || typeof(Task).IsAssignableFrom(method.ReturnType))
                    {
                        continue;
                    }

                    object[] arguments = method.GetParameters().Length == 0 ? [] : [locales[^1]];
                    yield return (name + "." + method.Name,
                        () => method.Invoke(view, BindingFlags.DoNotWrapExceptions, null, arguments, null));
                }
            }
        }
    }

    private static IEnumerable<(string Key, Func<CancellationToken, Task> Call)> AsyncMembers(
        Entities entities, IReadOnlyList<CultureInfo> locales)
    {
        foreach (var (name, _, contract, view) in Views(entities, locales))
        {
            foreach (MethodInfo method in contract.GetMethods())
            {
                var parameters = method.GetParameters();
                Task Call(CancellationToken token)
                {
                    object[] arguments = parameters.Length == 1 ? [token] : [locales[^1], token];
                    return (Task)method.Invoke(view, BindingFlags.DoNotWrapExceptions, null, arguments, null)!;
                }

                yield return (name + "." + method.Name + "/" + parameters.Length, Call);
            }
        }
    }

    private static Task<Exception?> OnItsOwnThread(Action call, SynchronizationContext? context = null)
    {
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                call();
                done.SetResult(null);
            }
            catch (Exception e)
            {
                done.SetResult(e);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return done.Task;
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        private int _posts;

        internal int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);
    }

    private sealed class NoStatuses : IMatchStatusDescriptions
    {
        public ValueTask<ILocalizedNamedValue?> DescribeAsync(
            long id, IReadOnlyList<CultureInfo> locales, CancellationToken cancellation = default) =>
            new((ILocalizedNamedValue?)null);
    }

    private sealed record NeverLoad(string View, string Name, string Reason);
}
