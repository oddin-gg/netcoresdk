using System.Collections.Immutable;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// A producer as the client holds it. What the feed sees of the producer reads as it is now, while
/// whether it is enabled reads as it was when the client got this object.
/// </summary>
internal sealed class ProducerView
{
    private readonly ProducerStateHolder _state;
    private readonly ProducerState _atCreation;
    private readonly TimeProvider _clock;

    internal ProducerView(ProducerStateHolder state, TimeProvider clock)
    {
        _state = state;
        _atCreation = state.Read();
        _clock = clock;
    }

    internal long GetId() => _atCreation.Description.Id;

    internal string GetName() => _atCreation.Description.Name;

    internal string GetDescription() => _atCreation.Description.Description;

    internal long GetLastMessageTimestamp() => _state.Read().LastMessageTimestamp;

    internal bool IsAvailable() => _atCreation.Description.Active;

    internal bool IsEnabled() => _atCreation.Enabled;

    internal bool IsFlaggedDown() => _state.Read().Down;

    internal string GetApiUrl() => _atCreation.Description.ApiUrl;

    internal ImmutableHashSet<ProducerScope> GetProducerScopes() => _atCreation.Scopes;

    internal long GetLastProcessedMessageGenTimestamp() => _state.Read().LastProcessedMessageGenTimestamp;

    internal long GetProcessingQueDelay()
        => _clock.GetUtcNow().ToUnixTimeMilliseconds() - _state.Read().LastProcessedMessageGenTimestamp;

    /// <summary>
    /// The resume point once the recovery actor has published one, before that the client's
    /// recovery start; null for a full snapshot.
    /// </summary>
    internal DateTimeOffset? GetTimestampForRecovery()
    {
        var now = _state.Read();
        var millis = now.ResumePoint == ProducerState.NoResumePoint ? now.RecoveryFrom : now.ResumePoint;
        return millis > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(millis) : null;
    }

    internal int GetStatefulRecoveryWindowInMinutes() => _atCreation.Description.StatefulRecoveryWindowInMinutes;

    internal Recovery? GetRecoveryInfo() => _state.Read().RecoveryInfo;

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.CurrentCulture, $"{_atCreation.Description.Id}-{_atCreation.Description.Name}");
}
