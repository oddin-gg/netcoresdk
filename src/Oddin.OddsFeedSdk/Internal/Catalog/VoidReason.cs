using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// Why a market was voided, as the API describes it. Immutable.
/// </summary>
internal sealed record VoidReason : IMarketVoidReason
{
    /// <param name="id">the reason's id</param>
    /// <param name="name">its name</param>
    /// <param name="description">its description</param>
    /// <param name="template">the message with its parameters left in, such as <c>Late by {minutes} minutes</c>, or null</param>
    /// <param name="params">the names of its parameters, in order</param>
    internal VoidReason(int id, string name, string description, string? template, IReadOnlyList<string> @params)
    {
        ArgumentNullException.ThrowIfNull(@params);
        Id = id;
        Name = name;
        Description = description;
        Template = template;
        Params = Array.AsReadOnly([.. @params]);
    }

    public int Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string? Template { get; }

    public IReadOnlyList<string> Params { get; }

    IEnumerable<string> IMarketVoidReason.Params => new List<string>(Params);

    public bool Equals(VoidReason? other) =>
        other is not null
        && Id == other.Id
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Description, other.Description, StringComparison.Ordinal)
        && string.Equals(Template, other.Template, StringComparison.Ordinal)
        && Params.SequenceEqual(other.Params, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Name, StringComparer.Ordinal);
        hash.Add(Description, StringComparer.Ordinal);
        hash.Add(Template, StringComparer.Ordinal);
        foreach (var param in Params)
            hash.Add(param, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
