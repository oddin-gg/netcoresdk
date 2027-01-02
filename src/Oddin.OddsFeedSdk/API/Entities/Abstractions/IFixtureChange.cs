using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A change of a fixture.</summary>
public interface IFixtureChange
{
    /// <summary>The id of the sport event whose fixture changed.</summary>
    URN SportEventId { get; }

    /// <summary>When the fixture changed.</summary>
    DateTime UpdateTime { get; }
}
