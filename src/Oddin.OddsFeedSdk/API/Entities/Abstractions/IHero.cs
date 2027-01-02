namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A Dota 2 hero.</summary>
public interface IHero
{
    long Id { get; }

    string Name { get; }

    /// <summary>The key market specifiers use to name the hero, e.g. "pudge".</summary>
    string Key { get; }

    /// <summary>Full URL of the hero icon, or null when the hero has no icon.</summary>
    string? IconPath { get; }
}
