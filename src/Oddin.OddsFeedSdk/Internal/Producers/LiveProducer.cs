using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// A producer as the client holds it: every member reads the producer's state at the call.
/// </summary>
internal sealed class LiveProducer : IProducer
{
    private readonly ProducerStateHolder _state;
    private readonly TimeProvider _clock;
    private readonly Lock _recoveryInfoLock = new();
    private Recovery? _cachedRecovery;
    private RecoveryInfo? _cachedInfo;

    internal LiveProducer(ProducerStateHolder state, TimeProvider clock)
    {
        _state = state;
        _clock = clock;
    }

    public int Id => checked((int)_state.Read().Description.Id);

    public string Name => _state.Read().Description.Name;

    public string Description => _state.Read().Description.Description;

    public long LastMessageTimestamp => _state.Read().LastMessageTimestamp;

    public bool IsAvailable => _state.Read().Description.Active;

    public bool IsDisabled => !_state.Read().Enabled;

    public bool IsProducerDown => _state.Read().Down;

    public string ApiUrl => _state.Read().Description.ApiUrl;

    public IEnumerable<ProducerScope> ProducerScopes => Producers.OrderedScopes(_state.Read().Description.Scopes);

    public long LastProcessedMessageGenTimestamp => _state.Read().LastProcessedMessageGenTimestamp;

    public long ProcessingQueDelay
        => _clock.GetUtcNow().ToUnixTimeMilliseconds() - _state.Read().LastProcessedMessageGenTimestamp;

    public long TimestampForRecovery
    {
        get
        {
            var now = _state.Read();
            var millis = now.ResumePoint == ProducerState.NoResumePoint ? now.RecoveryFrom : now.ResumePoint;
            return millis > 0 ? millis : 0;
        }
    }

    public int StatefulRecoveryWindowInMinutes => _state.Read().Description.StatefulRecoveryWindowInMinutes;

    public IRecoveryInfo? RecoveryInfo
    {
        get
        {
            // The state is read under the lock too: a reader that read an old record before the
            // lock could put it over a newer one, and two later readers of the same record would
            // then get different objects.
            lock (_recoveryInfoLock)
            {
                var recovery = _state.Read().RecoveryInfo;
                if (recovery is null)
                {
                    return null;
                }

                if (_cachedRecovery != recovery)
                {
                    _cachedRecovery = recovery;
                    _cachedInfo = new RecoveryInfo(
                        recovery.After,
                        recovery.Timestamp,
                        recovery.RequestId,
                        recovery.NodeId,
                        recovery.Successful);
                }

                return _cachedInfo;
            }
        }
    }
}
