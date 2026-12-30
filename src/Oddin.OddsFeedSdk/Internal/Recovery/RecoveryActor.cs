namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The actor's handling of one fact: a skeleton until the actor is written. A case that does work of
/// the actor around the machine call throws instead of calling only half of it.
/// </summary>
internal sealed class RecoveryActor
{
    private readonly RecoveryMachine _machine;

    internal RecoveryActor(RecoveryMachine machine) => _machine = machine;

    internal void Handle(Fact fact)
    {
        switch (fact)
        {
            case Fact.Opened:
                throw new NotImplementedException("the actor's transports are not written yet");
            case Fact.Closed:
                throw new NotImplementedException("the actor's transports and samples at close are not written yet");
            case Fact.Start start:
                _machine.Start(start.At);
                break;
            case Fact.Alives:
                throw new NotImplementedException("the actor's alive slots are not written yet");
            case Fact.Processed processed:
                _machine.Processed(
                    processed.Session,
                    processed.ProducerId,
                    processed.GeneratedAt,
                    processed.MarkAt,
                    processed.Taken,
                    processed.QueueEpoch,
                    processed.RequestId,
                    processed.Done);
                break;
            case Fact.SessionAlive alive:
                _machine.SessionAlive(
                    alive.Session,
                    alive.ProducerId,
                    alive.GeneratedAt,
                    alive.MarkAt,
                    alive.Taken,
                    alive.QueueEpoch,
                    alive.Subscribed);
                break;
            case Fact.SnapshotComplete:
                throw new NotImplementedException("the actor's queued completions are not written yet");
            case Fact.RecoveryDiscarded:
                throw new NotImplementedException("the actor's queued discards are not written yet");
            case Fact.ChannelLost lost:
                _machine.ChannelLost(lost.Session, lost.QueueEpoch);
                break;
            case Fact.ChannelReopened reopened:
                _machine.ChannelReopened(reopened.Session, reopened.QueueEpoch);
                break;
            case Fact.Connection connection:
                if (connection.Up)
                {
                    _machine.ConnectionUp();
                }
                else
                {
                    _machine.ConnectionDown();
                }

                break;
            case Fact.Answered answered:
                _machine.Answered(answered.RequestId, answered.Outcome);
                break;
            case Fact.ResetDone reset:
                _machine.ResetDone(reset.Session, reset.Number, reset.Replaced, reset.Ended, reset.QueueEpoch);
                break;
            case Fact.RecoverEvent recover:
                _machine.RecoverEvent(recover.ProducerId, recover.EventId, recover.Stateful, recover.Reply);
                break;
            case Fact.StateChanged:
                throw new NotImplementedException("the actor's waiting alives are not written yet");
            case Fact.Tick:
                _machine.Tick();
                break;
            case Fact.Closing:
                _machine.Closing();
                break;
            default:
                throw new UnhandledFactException(fact);
        }
    }
}
