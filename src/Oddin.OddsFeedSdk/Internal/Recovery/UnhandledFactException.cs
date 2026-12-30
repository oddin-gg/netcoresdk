namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>A fact the actor's switch has no case for.</summary>
internal sealed class UnhandledFactException : Exception
{
    internal UnhandledFactException(Fact fact)
        : base($"Unhandled fact {fact.GetType().FullName}")
    {
    }
}
