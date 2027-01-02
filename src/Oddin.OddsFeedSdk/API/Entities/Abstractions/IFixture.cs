using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The fixture of a match.</summary>
public interface IFixture
{
    /// <summary>The id of the fixture.</summary>
    URN Id { get; }

    /// <summary>When the fixture starts.</summary>
    DateTime? StartTime { get; }

    /// <summary>The extra information of the fixture.</summary>
    IReadOnlyDictionary<string, string> ExtraInfo { get; }

    /// <summary>The TV channels of the fixture.</summary>
    IEnumerable<ITvChannel>? TvChannels { get; }
}
