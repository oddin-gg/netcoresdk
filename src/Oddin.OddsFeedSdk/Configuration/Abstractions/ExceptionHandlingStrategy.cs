namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>What a getter does when it cannot load what it returns: throw, or return null.</summary>
public enum ExceptionHandlingStrategy
{
    /// <summary>The getter throws.</summary>
    THROW = 0,

    /// <summary>The getter returns null.</summary>
    CATCH = 1
}
