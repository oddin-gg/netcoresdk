namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>A response that could not be decoded: not well-formed, of another type, or a value the class cannot hold.</summary>
internal sealed class DecodeException : Exception
{
    internal DecodeException(string message)
        : base(message)
    {
    }

    internal DecodeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
