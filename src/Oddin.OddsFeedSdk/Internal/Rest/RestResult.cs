using System.Net.Http.Headers;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>Why a call ended.</summary>
internal enum RestEnd
{
    /// <summary>The exchange finished and its answer arrived.</summary>
    Answered,

    /// <summary>The exchange failed before any answer's headers arrived.</summary>
    NoAnswer,

    /// <summary>The call's deadline passed before the exchange finished.</summary>
    TimedOut,

    /// <summary>The caller cancelled the call.</summary>
    Cancelled,

    /// <summary>The transport was disposed.</summary>
    Closed,
}

/// <summary>What one call came to.</summary>
internal sealed class RestResult
{
    internal RestResult(
        HttpMethod method,
        Uri uri,
        int status,
        HttpResponseHeaders? headers,
        byte[] body,
        RestEnd end,
        Exception? failure,
        bool succeeded)
    {
        Method = method;
        Uri = uri;
        Status = status;
        Headers = headers;
        Body = body;
        End = end;
        Failure = failure;
        Succeeded = succeeded;
    }

    internal HttpMethod Method { get; }

    internal Uri Uri { get; }

    /// <summary>The status, or 0 when no headers arrived.</summary>
    internal int Status { get; }

    /// <summary>The response headers, or null when no answer arrived.</summary>
    internal HttpResponseHeaders? Headers { get; }

    /// <summary>The body as far as it was read. May be empty when the deadline, a cancellation or the close ended the call.</summary>
    internal byte[] Body { get; }

    internal RestEnd End { get; }

    /// <summary>The exception that broke the call off, or null.</summary>
    internal Exception? Failure { get; }

    /// <summary>A 2xx, and the body came whole or the call did not need it.</summary>
    internal bool Succeeded { get; }

    public override string ToString() =>
        $"{Method} {Uri}: {Status}, {End}{(Failure is null ? string.Empty : ", failed: " + Failure)}";
}
