namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>Why a market was voided.</summary>
public interface IMarketVoidReason
{
    /// <summary>The id of the void reason.</summary>
    int Id { get; }

    /// <summary>The name of the void reason.</summary>
    string Name { get; }

    /// <summary>The description of the void reason.</summary>
    string Description { get; }

    /// <summary>The template of the void reason's message, or null when it has none.</summary>
    string? Template { get; }

    /// <summary>The names of the template's parameters.</summary>
    IEnumerable<string> Params { get; }
}
