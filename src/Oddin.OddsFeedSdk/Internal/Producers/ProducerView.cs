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
    private readonly ProducerDescription _atCreation;
    private readonly ImmutableHashSet<ProducerScope> _scopes;
    private readonly TimeProvider _clock;
    private readonly long _lastMessageTimestamp;
    private readonly bool _flaggedDown;
    private readonly long _lastProcessedMessageGenTimestamp;
    private readonly long _resumePoint;
    private readonly long _recoveryFrom;
    private readonly Recovery? _recoveryInfo;

    internal ProducerView(ProducerDescription atCreation, ImmutableHashSet<ProducerScope> scopes, TimeProvider clock)
    {
        _atCreation = atCreation;
        _scopes = scopes;
        _clock = clock;
        _lastMessageTimestamp = 0;
        _flaggedDown = true;
        _lastProcessedMessageGenTimestamp = 0;
        _resumePoint = -1;
        _recoveryFrom = 0;
        _recoveryInfo = null;
    }

    internal long GetId() => _atCreation.Id;

    internal string GetName() => _atCreation.Name;

    internal string GetDescription() => _atCreation.Description;

    internal long GetLastMessageTimestamp() => _lastMessageTimestamp;

    internal bool IsAvailable() => _atCreation.Active;

    internal bool IsEnabled() => _atCreation.Active;

    internal bool IsFlaggedDown() => _flaggedDown;

    internal string GetApiUrl() => _atCreation.ApiUrl;

    /// <summary>A new set each time, the caller's own.</summary>
    internal ImmutableHashSet<ProducerScope> GetProducerScopes() => ImmutableHashSet.CreateRange(_scopes);

    internal long GetLastProcessedMessageGenTimestamp() => _lastProcessedMessageGenTimestamp;

    internal long GetProcessingQueDelay()
        => _clock.GetUtcNow().ToUnixTimeMilliseconds() - _lastProcessedMessageGenTimestamp;

    /// <summary>The resume point once the recovery actor has published one, before that the client's recovery start; null for a full snapshot.</summary>
    internal DateTimeOffset? GetTimestampForRecovery()
    {
        var millis = _resumePoint == -1 ? _recoveryFrom : _resumePoint;
        return millis > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(millis) : null;
    }

    internal int GetStatefulRecoveryWindowInMinutes() => _atCreation.StatefulRecoveryWindowInMinutes;

    internal Recovery? GetRecoveryInfo() => _recoveryInfo;

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.CurrentCulture, $"{_atCreation.Id}-{_atCreation.Name}");
}
