using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Managers.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// The client's <see cref="IHeroManager"/>, over the Dota 2 heroes catalog: a read that cannot get the
/// list gives an empty collection or null, never an exception, as 1.1.39 documents. A hero the catalog
/// does not have is null; a list is never one with only part of what it should have, and is a
/// read-only list that never changes after it was returned.
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed partial class HeroManager : IHeroManager, IAsyncHeroManager
{
    private static readonly IReadOnlyCollection<IHero> None = Array.AsReadOnly(Array.Empty<IHero>());

    private readonly Heroes _heroes;
    private readonly ILogger _logger;

    internal HeroManager(Heroes heroes, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _heroes = heroes;
        _logger = logger;
    }

    /// <summary>Every Dota 2 hero, by id; empty when the list cannot be had.</summary>
    public IReadOnlyCollection<IHero> GetHeroes() =>
        Blocking.Wait(new ValueTask<IReadOnlyCollection<IHero>>(GetHeroesAsync(CancellationToken.None)));

    /// <summary>The hero with the key; null when the list does not have it or cannot be had.</summary>
    public IHero? GetHeroByKey(string key) =>
        Blocking.Wait(new ValueTask<IHero?>(GetHeroByKeyAsync(key, CancellationToken.None)));

    /// <summary>Every Dota 2 hero, by id; empty when the list cannot be had.</summary>
    public async Task<IReadOnlyCollection<IHero>> GetHeroesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _heroes.AllAsync(cancellation: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failed)
        {
            LogNotRead(_logger, "heroes not read, an empty list returned", failed);
            return None;
        }
    }

    /// <summary>The hero with the key; null when the list does not have it or cannot be had.</summary>
    public async Task<IHero?> GetHeroByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        if (key is null)
            return null;
        try
        {
            return await _heroes.HeroAsync(key, cancellation: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failed)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string hero = Quoted.Short(key);
                LogNotRead(_logger, "hero " + hero + " not read, null returned", failed);
            }

            return null;
        }
    }

    /// <summary>Drops the list, so the next read fetches it again.</summary>
    internal void ClearHeroes() => _heroes.Clear();

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "{Text}")]
    private static partial void LogNotRead(ILogger logger, string text, Exception? exception);
}
