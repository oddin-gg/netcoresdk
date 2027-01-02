using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A TV channel that shows a fixture.</summary>
public interface ITvChannel
{
    /// <summary>The name of the channel.</summary>
    string Name { get; }

    /// <summary>When the broadcast starts.</summary>
    DateTime? StartTime { get; }

    /// <summary>The URL of the stream.</summary>
    string? StreamUrl { get; }

    /// <summary>The language of the broadcast.</summary>
    CultureInfo? Language { get; }
}
