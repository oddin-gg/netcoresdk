using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The status of a competition.</summary>
public interface ICompetitionStatus
{
    /// <summary>The id of the winner of the competition.</summary>
    URN? WinnerId { get; }

    /// <summary>The status of the competition.</summary>
    EventStatus Status { get; }

    /// <summary>The properties of the status.</summary>
    IReadOnlyDictionary<string, object> Properties { get; }
}
