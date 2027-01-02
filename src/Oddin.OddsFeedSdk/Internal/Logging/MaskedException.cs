namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// An exception whose message, stack trace and text have had the access token taken out, and whose
/// answer of the server is kept on one line and cut to a length.
/// </summary>
internal sealed class MaskedException : Exception
{
    private readonly string? _stackTrace;
    private readonly string _text;

    internal MaskedException(string message, string? stackTrace, string text)
        : base(message)
    {
        _stackTrace = stackTrace;
        _text = text;
    }

    public override string? StackTrace => _stackTrace;

    public override string ToString() => _text;
}
