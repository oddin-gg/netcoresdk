namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A specifier a market description takes, such as its variant.</summary>
public interface ISpecifier
{
    /// <summary>The name of the specifier.</summary>
    string Name { get; }

    /// <summary>The type of the specifier.</summary>
    string Type { get; }
}
