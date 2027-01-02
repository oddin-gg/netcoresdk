namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A value with an id and a description.</summary>
public interface INamedValue
{
    /// <summary>The id of the value.</summary>
    long Id { get; }

    /// <summary>The description of the value.</summary>
    string? Description { get; }
}
