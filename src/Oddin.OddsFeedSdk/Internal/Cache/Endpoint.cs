namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// An endpoint as a source of an entity's fields: the fields it is the authoritative source of, and
/// of those the ones it always sends when they exist, so that their absence means they are gone - a
/// localized field in the locale of the response, a shared one in any. Each field of an entity has
/// exactly one authoritative endpoint; the fields the feed owns are not an entity's but its live
/// state's. Two endpoints with the same name and the same fields are one endpoint.
/// </summary>
internal sealed class Endpoint : IEquatable<Endpoint>
{
    private readonly HashSet<Field> _authoritativeFor;
    private readonly HashSet<Field> _alwaysSent;

    /// <param name="name">for messages, such as <c>competitor profile</c></param>
    /// <param name="authoritativeFor">the fields it is the authoritative source of</param>
    /// <param name="alwaysSent">of those, the ones it always sends when they exist</param>
    internal Endpoint(string name, IEnumerable<Field> authoritativeFor, IEnumerable<Field> alwaysSent)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(authoritativeFor);
        ArgumentNullException.ThrowIfNull(alwaysSent);
        Name = name;
        _authoritativeFor = new HashSet<Field>(authoritativeFor);
        _alwaysSent = new HashSet<Field>(alwaysSent);
        foreach (var field in _alwaysSent)
        {
            if (!_authoritativeFor.Contains(field))
            {
                throw new ArgumentException(name + " always sends " + field + " but is not authoritative for it");
            }
        }
    }

    internal string Name { get; }

    internal IReadOnlySet<Field> AuthoritativeFor => _authoritativeFor;

    internal IReadOnlySet<Field> AlwaysSent => _alwaysSent;

    public bool Equals(Endpoint? other)
    {
        return ReferenceEquals(this, other)
               || (other is not null
                   && Name == other.Name
                   && _authoritativeFor.SetEquals(other._authoritativeFor)
                   && _alwaysSent.SetEquals(other._alwaysSent));
    }

    public override bool Equals(object? obj) => Equals(obj as Endpoint);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);

    public override string ToString() => Name;
}
