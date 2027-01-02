using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Messages;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The names of players and competitors by id, read from the profile caches as the entities read
/// them: the profile in the culture, loaded when missing or out of date, and the name in it. An API
/// failure is thrown as it is, not through the exception strategy; an entity the API does not
/// describe is not found, as the entity's own getter says.
/// </summary>
internal sealed class ProfileNames(ProfileCaches profiles) : IProfileNames
{
    private readonly ProfileCaches _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));

    public ValueTask<string?> PlayerAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return PlayerCoreAsync(id, culture, cancellation);
    }

    public ValueTask<string?> CompetitorAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return CompetitorCoreAsync(id, culture, cancellation);
    }

    private async ValueTask<string?> PlayerCoreAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        Entry entry = await _profiles.PlayerAsync(id, culture, cancellation: cancellation).ConfigureAwait(false);
        return Entities.Found(entry, PlayerProfile, culture, "player " + id).Get(PlayerName, culture);
    }

    private async ValueTask<string?> CompetitorCoreAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        Entry entry = await _profiles.CompetitorAsync(id, culture, cancellation: cancellation).ConfigureAwait(false);
        return Entities.Found(entry, CompetitorProfile, culture, "competitor " + id).Get(CompetitorName, culture);
    }
}
