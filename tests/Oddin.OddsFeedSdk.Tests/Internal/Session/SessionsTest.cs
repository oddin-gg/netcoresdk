using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

/// <summary>The plan the open follows, as 1.1's open worked it out.</summary>
public class SessionsTest
{
    private const string Duplicate = "There are duplicate message interests across created sessions!";
    private const string AllAlone = "AllMessages interest can be used only if it's there is a single session created!";
    private const string Priority =
        "Cannot combine priority message interest (high priority / low priority) with other types (prematch / live)!";

    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Tournament = new("od:tournament:7");

    private static readonly IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> Producers =
        new Dictionary<long, ImmutableHashSet<ProducerScope>>
        {
            [1] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [2] = ImmutableHashSet.Create(ProducerScope.Live),
            [3] = ImmutableHashSet.Create(ProducerScope.Live, ProducerScope.Prematch),
        };

    private static readonly FakeFeed Feed = new();

    private static MessageInterest Specific(params URN[] events) => MessageInterest.SpecificEventsOnly(events);

    private static OddsFeedSession Spec(int id, MessageInterest interest, params URN[] events)
    {
        if (events.Length > 0 && interest.MessageInterestType == MessageInterestType.SpecificEvents)
            interest = Specific(events);
        return new OddsFeedSession(id, interest, Feed, NullLogger.Instance);
    }

    private static MessageInterest[] AllInterests()
        => new[]
        {
            MessageInterest.AllMessages,
            MessageInterest.LiveMessagesOnly,
            MessageInterest.PrematchMessagesOnly,
            MessageInterest.HighPriorityMessages,
            MessageInterest.LowPriorityMessages,
            MessageInterest.SystemAliveOnlyMessages,
            Specific(Match),
        };

    [Fact]
    public void OneSessionMayHaveAnyInterest()
    {
        foreach (MessageInterest interest in AllInterests())
        {
            SessionRules.Validate(new[] { interest });
        }
    }

    [Fact]
    public void TheCombinationsClientsUseAreAllowed()
    {
        foreach (MessageInterest[] interests in new[]
                 {
                     new[] { MessageInterest.HighPriorityMessages, MessageInterest.LowPriorityMessages },
                     new[] { MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly },
                     new[] { MessageInterest.LiveMessagesOnly, MessageInterest.SystemAliveOnlyMessages },
                     new[]
                     {
                         MessageInterest.PrematchMessagesOnly,
                         MessageInterest.LiveMessagesOnly,
                         Specific(Match),
                         MessageInterest.SystemAliveOnlyMessages,
                     },
                     new[]
                     {
                         MessageInterest.HighPriorityMessages,
                         MessageInterest.LowPriorityMessages,
                         Specific(Match),
                         MessageInterest.SystemAliveOnlyMessages,
                     },
                     new[] { Specific(Match), MessageInterest.SystemAliveOnlyMessages },
                 })
        {
            SessionRules.Validate(interests);
        }
    }

    [Fact]
    public void TwoSessionsOfOneInterestAreRefusedBeforeAnythingElse()
    {
        foreach (MessageInterest interest in AllInterests())
        {
            Refused(new[] { interest, interest }, Duplicate);
        }

        Refused(
            new[]
            {
                MessageInterest.LiveMessagesOnly,
                MessageInterest.HighPriorityMessages,
                MessageInterest.LiveMessagesOnly,
            },
            Duplicate);
        Refused(
            new[]
            {
                MessageInterest.AllMessages,
                MessageInterest.LiveMessagesOnly,
                MessageInterest.LiveMessagesOnly,
            },
            Duplicate);
    }

    [Fact]
    public void AllIsRefusedNextToAnyOtherSession()
    {
        foreach (MessageInterest interest in AllInterests())
        {
            if (interest.MessageInterestType != MessageInterestType.All)
            {
                Refused(new[] { MessageInterest.AllMessages, interest }, AllAlone);
                Refused(new[] { interest, MessageInterest.AllMessages }, AllAlone);
            }
        }

        Refused(
            new[]
            {
                MessageInterest.AllMessages,
                MessageInterest.HighPriorityMessages,
                MessageInterest.LiveMessagesOnly,
            },
            AllAlone);
    }

    [Fact]
    public void APriorityInterestIsRefusedNextToALiveOrAPrematchOne()
    {
        foreach (MessageInterest priority in new[]
                 {
                     MessageInterest.HighPriorityMessages,
                     MessageInterest.LowPriorityMessages,
                 })
        {
            foreach (MessageInterest scoped in new[]
                     {
                         MessageInterest.LiveMessagesOnly,
                         MessageInterest.PrematchMessagesOnly,
                     })
            {
                Refused(new[] { priority, scoped }, Priority);
                Refused(new[] { scoped, MessageInterest.SystemAliveOnlyMessages, priority }, Priority);
            }
        }

        Refused(
            new[]
            {
                MessageInterest.HighPriorityMessages,
                MessageInterest.LowPriorityMessages,
                MessageInterest.LiveMessagesOnly,
                MessageInterest.PrematchMessagesOnly,
            },
            Priority);
    }

    /// <summary>Every set of distinct interests, against the three rules read as one.</summary>
    [Fact]
    public void EveryCombinationOfDistinctInterestsFollowsTheRules()
    {
        MessageInterest[] values = AllInterests();
        for (int mask = 1; mask < 1 << values.Length; mask++)
        {
            var interests = new List<MessageInterest>();
            for (int bit = 0; bit < values.Length; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    interests.Add(values[bit]);
                }
            }

            bool several = interests.Count > 1;
            bool priority = interests.Contains(MessageInterest.HighPriorityMessages)
                            || interests.Contains(MessageInterest.LowPriorityMessages);
            bool scoped = interests.Contains(MessageInterest.LiveMessagesOnly)
                          || interests.Contains(MessageInterest.PrematchMessagesOnly);
            if (several && interests.Contains(MessageInterest.AllMessages))
            {
                Refused(interests, AllAlone);
            }
            else if (several && priority && scoped)
            {
                Refused(interests, Priority);
            }
            else
            {
                SessionRules.Validate(interests);
            }
        }
    }

    [Fact]
    public void APlanOfSessionsThatDoNotCombineIsRefused()
    {
        var sessions = new[] { Spec(1, MessageInterest.LiveMessagesOnly), Spec(2, MessageInterest.AllMessages) };

        var exception = Assert.Throws<InvalidOperationException>(() => SessionRules.Plan(sessions, Producers, null));
        Assert.Equal(AllAlone, exception.Message);
    }

    [Fact]
    public void APlanNeedsSessions()
    {
        Assert.Throws<ArgumentException>(() => SessionRules.Plan(Array.Empty<OddsFeedSession>(), Producers, null));
    }

    [Fact]
    public void EachSessionIsBoundWithItsInterestsKeysTheCompletionsOfItsNodeAndTheAlives()
    {
        var plan = SessionRules.Plan(
            new[] { Spec(1, MessageInterest.LiveMessagesOnly), Spec(2, MessageInterest.PrematchMessagesOnly) },
            Producers,
            4);

        AssertKeys(
            plan.Sessions[0].RoutingKeys,
            "*.*.live.*.*.*.*.4.#",
            "*.*.live.*.*.*.*.-.#",
            "-.-.-.snapshot_complete.-.-.-.4",
            "-.-.-.alive.#");
        AssertKeys(
            plan.Sessions[1].RoutingKeys,
            "*.pre.*.*.*.*.*.4.#",
            "*.pre.*.*.*.*.*.-.#",
            "-.-.-.snapshot_complete.-.-.-.4",
            "-.-.-.alive.#");
        Assert.All(plan.Sessions, session => Assert.True(session.TakesSnapshotComplete));
    }

    [Fact]
    public void TheLowPrioritySessionNextToAHighPriorityOneTakesItsOwnCopyOfTheCompletions()
    {
        var plan = SessionRules.Plan(
            new[] { Spec(1, MessageInterest.LowPriorityMessages), Spec(2, MessageInterest.HighPriorityMessages) },
            Producers,
            null);

        // as the high priority one's: the queue's copy sits right behind the replay the queue took, which is what a
        // recovery's completion waits for
        var low = plan.Sessions[0];
        Assert.True(low.TakesSnapshotComplete);
        AssertKeys(
            low.RoutingKeys,
            "lo.*.*.*.*.*.*.#",
            "-.-.-.snapshot_complete.-.-.-.-",
            "-.-.-.alive.#");
        Assert.Equal(new SessionInfo(1, MessageInterest.LowPriorityMessages, true), low.Info);
        var high = plan.Sessions[1];
        Assert.True(high.TakesSnapshotComplete);
        AssertKeys(
            high.RoutingKeys,
            "hi.*.*.*.*.*.*.#",
            "-.-.-.snapshot_complete.-.-.-.-",
            "-.-.-.alive.#");
        Assert.Equal(new SessionInfo(2, MessageInterest.HighPriorityMessages, true), high.Info);

        var alone = SessionRules.Plan(new[] { Spec(1, MessageInterest.LowPriorityMessages) }, Producers, null);
        Assert.True(alone.Sessions[0].TakesSnapshotComplete);
    }

    [Fact]
    public void ASpecifiedMatchesSessionIsBoundToEachOfItsEvents()
    {
        var plan = SessionRules.Plan(new[] { Spec(1, Specific(Match, Tournament)) }, Producers, null);

        var session = plan.Sessions[0];
        AssertKeys(
            session.RoutingKeys,
            "#.od:match.198314.#",
            "#.od:tournament.7.#",
            "-.-.-.snapshot_complete.-.-.-.-",
            "-.-.-.alive.#");
        Assert.True(session.TakesSnapshotComplete);
    }

    [Fact]
    public void TheSessionTheRecoveryActorKnowsCarriesItsEvents()
    {
        var plan = SessionRules.Plan(
            new[] { Spec(1, Specific(Match, Tournament)), Spec(2, MessageInterest.LiveMessagesOnly) },
            Producers,
            null);

        var specified = plan.Sessions[0].Info;
        Assert.Equal(2, specified.Events().Count);
        Assert.Contains(Match, specified.Events());
        Assert.Contains(Tournament, specified.Events());
        Assert.True(specified.Receives(Match));
        Assert.False(specified.Receives(new URN("od:match:1")));
        Assert.True(plan.Sessions[1].Info.Receives(new URN("od:match:1")));
    }

    [Fact]
    public void AnotherInterestIgnoresTheEventsItWasGiven()
    {
        // in 2.0 the events belong to the interest, and only a specified-matches interest has any
        var plan = SessionRules.Plan(new[] { Spec(1, MessageInterest.LiveMessagesOnly) }, Producers, null);

        Assert.Empty(MessageInterest.LiveMessagesOnly.Events);
        AssertKeys(
            plan.Sessions[0].RoutingKeys,
            "*.*.live.*.*.*.*.#",
            "-.-.-.snapshot_complete.-.-.-.-",
            "-.-.-.alive.#");
    }

    /// <summary>
    ///     Against a transcription of 1.1's <c>generateKeys</c>, for every combination the validation lets through.
    ///     The one deviation is the low priority session beside a high priority one, which 1.1 bound with no snapshot
    ///     completes, and the 2.0 feed binds with them: a recovery's completion waits for the copy each queue holds.
    ///     A specified-matches session without events cannot be made in 2.0, so those combinations are left out.
    /// </summary>
    [Fact]
    public void EveryAllowedCombinationIsBoundAs0xBoundIt()
    {
        MessageInterest[] values = AllInterests();
        int checkedCombinations = 0;
        for (int mask = 1; mask < 1 << values.Length; mask++)
        {
            var sessions = new List<OddsFeedSession>();
            for (int bit = 0; bit < values.Length; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    sessions.Add(Spec(sessions.Count + 1, values[bit], Match, Tournament));
                }
            }

            if (!Allowed(sessions))
            {
                continue;
            }

            foreach (int? nodeId in new int?[] { null, 9 })
            {
                foreach (bool withEvents in new[] { true, false })
                {
                    if (!withEvents
                        && sessions.Any(session =>
                            session.Interest.MessageInterestType == MessageInterestType.SpecificEvents))
                    {
                        continue;
                    }

                    var planned = withEvents ? sessions : WithoutEvents(sessions);
                    var plan = SessionRules.Plan(planned, Producers, nodeId);
                    for (int i = 0; i < planned.Count; i++)
                    {
                        var session = plan.Sessions[i];
                        Assert.Same(planned[i], session.Session);
                        AssertKeys(session.RoutingKeys, LegacyKeys(planned[i].Interest, nodeId).ToArray());
                        Assert.Equal(
                            session.TakesSnapshotComplete,
                            session.RoutingKeys.Any(key => key.Contains("snapshot", StringComparison.Ordinal)));
                    }

                    checkedCombinations++;
                }
            }
        }

        Assert.True(checkedCombinations > 80, "combinations checked: " + checkedCombinations);
    }

    [Fact]
    public void TheProducersNoSessionAsksForAreDisabled()
    {
        Assert.Equal(new long[] { 1 }, Disabled(MessageInterest.LiveMessagesOnly));
        Assert.Equal(new long[] { 2 }, Disabled(MessageInterest.PrematchMessagesOnly));
        Assert.Empty(Disabled(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));
        Assert.Empty(Disabled(MessageInterest.LiveMessagesOnly, MessageInterest.SystemAliveOnlyMessages));
        Assert.Empty(Disabled(MessageInterest.PrematchMessagesOnly, Specific(Match)));
        foreach (MessageInterest interest in new[]
                 {
                     MessageInterest.AllMessages,
                     MessageInterest.HighPriorityMessages,
                     MessageInterest.LowPriorityMessages,
                     Specific(Match),
                 })
        {
            Assert.Empty(Disabled(interest));
        }

        Assert.Empty(SessionRules.Plan(new[] { Spec(1, MessageInterest.AllMessages) }, Producers, null).DisabledProducers);
        Assert.Empty(
            SessionRules.Plan(
                    new[] { Spec(1, MessageInterest.LiveMessagesOnly) },
                    new Dictionary<long, ImmutableHashSet<ProducerScope>>(),
                    null)
                .DisabledProducers);
    }

    [Fact]
    public void TheDisabledProducersAreInIdOrder()
    {
        var prematch = new Dictionary<long, ImmutableHashSet<ProducerScope>>
        {
            [40] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [3] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [17] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [5] = ImmutableHashSet.Create(ProducerScope.Live),
        };

        Assert.Equal(
            new long[] { 3, 17, 40 },
            SessionRules.Plan(new[] { Spec(1, MessageInterest.LiveMessagesOnly) }, prematch, null).DisabledProducers);
    }

    private static void Refused(IReadOnlyList<MessageInterest> interests, string message)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SessionRules.Validate(interests));
        Assert.Equal(message, exception.Message);
        Assert.Null(exception.InnerException);
    }

    private static bool Allowed(IReadOnlyList<OddsFeedSession> sessions)
    {
        try
        {
            SessionRules.Validate(sessions.Select(session => session.Interest).ToList());
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static IReadOnlyList<long> Disabled(params MessageInterest[] interests)
    {
        var sessions = new List<OddsFeedSession>();
        for (int i = 0; i < interests.Length; i++)
        {
            sessions.Add(Spec(i + 1, interests[i], Match));
        }

        return SessionRules.Plan(sessions, Producers, null).DisabledProducers;
    }

    private static List<OddsFeedSession> WithoutEvents(IReadOnlyList<OddsFeedSession> sessions)
        => sessions.Select(session => Spec(session.Id, session.Interest)).ToList();

    /// <summary>
    ///     1.1's <c>OddsFeed.generateKeys</c> for one of the feed's sessions: the keys as 1.1 bound them, but for
    ///     the low priority session beside a high priority one, which 2.0 binds to the snapshot completes too.
    /// </summary>
    private static List<string> LegacyKeys(MessageInterest interest, int? nodeId)
    {
        string snapshotRoutingKey = string.Create(
            CultureInfo.InvariantCulture,
            $"-.-.-.snapshot_complete.-.-.-.{(nodeId == null ? "-" : nodeId.Value.ToString(CultureInfo.InvariantCulture))}");
        var keys = new List<string>();
        IEnumerable<string> basicRoutingKeys = interest.MessageInterestType == MessageInterestType.SpecificEvents
            ? interest.Events.Select(urn => $"#.{urn.Prefix}:{urn.Type}.{urn.Id}")
            : interest.RoutingKeys;
        foreach (string key in basicRoutingKeys)
        {
            string basicRoutingKey;
            if (nodeId != null)
            {
                keys.Add(key + "." + nodeId.Value.ToString(CultureInfo.InvariantCulture) + ".#");
                basicRoutingKey = key + ".-.#";
            }
            else
            {
                basicRoutingKey = key + ".#";
            }

            keys.Add(snapshotRoutingKey);
            keys.Add(basicRoutingKey);
        }

        if (interest.MessageInterestType != MessageInterestType.SystemAlive)
        {
            keys.Add(MessageInterest.SystemAliveOnlyMessages.RoutingKeys.First());
        }

        return keys.Distinct().ToList();
    }

    private static void AssertKeys(IReadOnlyList<string> actual, params string[] expected)
    {
        Assert.Equal(actual.Count, actual.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            expected.OrderBy(key => key, StringComparer.Ordinal),
            actual.OrderBy(key => key, StringComparer.Ordinal));
    }
}
