namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IFixture"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IFixture"/> can be cast to it.
/// </summary>
public interface IAsyncFixture
{
    /// <summary>When the fixture starts.</summary>
    Task<DateTime?> GetStartTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>The extra information of the fixture.</summary>
    Task<IReadOnlyDictionary<string, string>> GetExtraInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>The TV channels of the fixture.</summary>
    Task<IEnumerable<ITvChannel>?> GetTvChannelsAsync(CancellationToken cancellationToken = default);
}
