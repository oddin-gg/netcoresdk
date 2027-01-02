using System.Collections.Immutable;
using Oddin.OddsFeedSdk.API.Entities;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// One producer at one moment: what the producer list says about it, and what the feed has seen of
/// it since. Immutable; a change makes a new one.
/// </summary>
internal sealed record ProducerState(
    ProducerDescription Description,
    ImmutableHashSet<ProducerScope> Scopes,
    bool Enabled,
    long EnableEpoch,
    long PreviousEnableEpoch,
    long EarlierEnableEpoch,
    bool Down,
    long LastMessageTimestamp,
    long LastProcessedMessageGenTimestamp,
    long ResumePoint,
    long RecoveryFrom,
    bool FullSnapshotAtStart,
    Recovery? RecoveryInfo)
{
    /// <summary>The resume point before the recovery actor has published one.</summary>
    internal const long NoResumePoint = -1;

    /// <summary>The first state of a producer: down, no message yet, no resume point, no recovery.</summary>
    internal static ProducerState First(
        ProducerDescription description,
        ImmutableHashSet<ProducerScope> scopes,
        bool enabled) =>
        new(
            description,
            scopes,
            enabled,
            0,
            0,
            0,
            true,
            0,
            0,
            NoResumePoint,
            0,
            false,
            null);

    /// <summary>Enables or disables the producer and moves the three epochs in one write.</summary>
    internal ProducerState WithEnabled(bool value, long epoch)
    {
        var previous = EnableEpoch;
        var earlier = PreviousEnableEpoch;
        return this with
        {
            Enabled = value,
            EnableEpoch = epoch,
            PreviousEnableEpoch = previous,
            EarlierEnableEpoch = earlier
        };
    }
}

/// <summary>The current state of one producer, read and changed as a whole.</summary>
internal sealed class ProducerStateHolder
{
    private ProducerState _state;

    internal ProducerStateHolder(ProducerState state) => _state = state;

    internal ProducerState Read() => Volatile.Read(ref _state);

    internal void Update(Func<ProducerState, ProducerState> change)
    {
        while (true)
        {
            var current = Volatile.Read(ref _state);
            var next = change(current);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
            {
                return;
            }
        }
    }
}
