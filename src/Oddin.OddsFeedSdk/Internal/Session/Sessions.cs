using System.Collections.Immutable;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>
///     What the feed's open does with its sessions, worked out before it does any of it: whether their interests
///     combine, the keys each session's queue is bound with, and the producers no session asks for, which the feed
///     disables. Pure: it reads what it is given and touches nothing.
/// </summary>
internal static class Sessions
{
    internal const string DuplicateMessage = "There are duplicate message interests across created sessions!";

    internal const string AllAloneMessage =
        "AllMessages interest can be used only if it's there is a single session created!";

    internal const string PriorityMessage =
        "Cannot combine priority message interest (high priority / low priority) with other types (prematch / live)!";

    /// <summary>
    ///     Whether the interests of a feed's sessions combine, in 1.1's words and order: one session may have any
    ///     interest; of several, no two may share one, none may be <see cref="MessageInterestType.All" />, and the
    ///     priority interests do not mix with the live and prematch ones.
    /// </summary>
    /// <param name="interests">The interests of the feed's sessions.</param>
    internal static void Validate(IReadOnlyList<MessageInterest> interests)
    {
        if (interests.Count <= 1)
        {
            return;
        }

        var types = interests.Select(interest => interest.MessageInterestType).ToList();
        if (types.Count != types.Distinct().Count())
        {
            throw new InvalidOperationException(DuplicateMessage);
        }

        if (types.Contains(MessageInterestType.All))
        {
            throw new InvalidOperationException(AllAloneMessage);
        }

        bool hasPriority = types.Any(type =>
            type is MessageInterestType.HighPriority or MessageInterestType.LowPriority);
        bool hasMessages = types.Any(type => type is MessageInterestType.Prematch or MessageInterestType.Live);
        if (hasPriority && hasMessages)
        {
            throw new InvalidOperationException(PriorityMessage);
        }
    }

    /// <summary>The plan for the sessions, in their order.</summary>
    /// <param name="sessions">The feed's sessions, in the order they were built.</param>
    /// <param name="producers">The producers the API lists, each with its scopes, by id.</param>
    /// <param name="nodeId">The configured SDK node id, if any.</param>
    internal static PlanResult Plan(
        IReadOnlyList<OddsFeedSession> sessions,
        IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> producers,
        int? nodeId)
    {
        if (sessions.Count == 0)
        {
            throw new ArgumentException("no sessions to plan", nameof(sessions));
        }

        var interests = sessions.Select(session => session.Interest).ToList();
        Validate(interests);
        var planned = sessions.Select(session => new Planned(
            session,
            RoutingKeys.ForSession(session.Interest, nodeId),
            new SessionInfo(session.Id, session.Interest, true, session.Interest.Events))).ToList().AsReadOnly();
        return new PlanResult(planned, Disabled(interests, producers));
    }

    /// <summary>The producers no interest can receive messages from, in id order.</summary>
    private static System.Collections.ObjectModel.ReadOnlyCollection<long> Disabled(
        IReadOnlyList<MessageInterest> interests,
        IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> producers)
    {
        var requested = new HashSet<long>();
        foreach (MessageInterest interest in interests)
        {
            foreach ((long id, ImmutableHashSet<ProducerScope> scopes) in producers)
            {
                if (interest.IsProducerInScope(scopes))
                {
                    requested.Add(id);
                }
            }
        }

        return producers.Keys.Where(id => !requested.Contains(id)).Order().ToList().AsReadOnly();
    }

    /// <summary>What the feed's open does.</summary>
    /// <param name="Sessions">Each session with its keys, in the order it was built.</param>
    /// <param name="DisabledProducers">The producers to disable, since no session asks for them.</param>
    internal sealed record PlanResult(IReadOnlyList<Planned> Sessions, IReadOnlyList<long> DisabledProducers);

    /// <summary>One session of the plan.</summary>
    /// <param name="Session">The session.</param>
    /// <param name="RoutingKeys">What its queue is bound with.</param>
    /// <param name="Info">The session as the recovery actor knows it.</param>
    internal sealed record Planned(OddsFeedSession Session, IReadOnlyList<string> RoutingKeys, SessionInfo Info)
    {
        /// <summary>Whether its keys include the snapshot completions; always true here.</summary>
        internal bool TakesSnapshotComplete => Info.TakesSnapshotComplete();
    }
}
