using System.Net.Http.Headers;
using Oddin.OddsFeedSdk.Internal.Logging;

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

/// <summary>What one call came to: the answer of its last attempt, and why the call ended.</summary>
internal sealed record RestResult(HttpMethod Method, Uri Uri)
{
    /// <summary>The status, or 0 when no headers arrived.</summary>
    internal int Status { get; init; }

    /// <summary>The response headers, or null when no answer arrived.</summary>
    internal HttpResponseHeaders? Headers { get; init; }

    /// <summary>The body as far as it was read. May be empty when the deadline, a cancellation or the close ended the call.</summary>
    internal byte[] Body { get; init; } = Array.Empty<byte>();

    internal RestEnd End { get; init; } = RestEnd.NoAnswer;

    /// <summary>The exception that broke the last attempt off, or null.</summary>
    internal Exception? Failure { get; init; }

    /// <summary>A 2xx, and the body came whole or the call did not need it.</summary>
    internal bool Succeeded { get; init; }

    /// <summary>The feed's monotonic clock in milliseconds as the last attempt ended; 0 when none was made.</summary>
    internal long AtMono { get; init; }

    /// <summary>The wait a 429 asked for in <c>Retry-After</c>, or null when it is missing or not readable.</summary>
    internal TimeSpan? RetryAfter { get; init; }

    /// <summary>The number of attempts made.</summary>
    internal int Attempts { get; init; }

    /// <summary>Why the call failed, in the words of the Java SDK and without the access token; empty for a success.</summary>
    internal string Why { get; init; } = string.Empty;

    /// <summary>The address as a failure text shows it: the access token masked, then cut.</summary>
    internal string Address(TokenMask mask) =>
        Quoted.Short(mask.Text(Uri.AbsoluteUri), Quoted.MaxTextLength);

    /// <summary>The failure text of 0.0.x, which a client's logs may be matching.</summary>
    internal string FailureText(TokenMask mask)
    {
        var action = Method.Method switch
        {
            "GET" => "Failed to get data",
            "PUT" => "Failed to put data",
            "DELETE" => "Failed to delete data",
            _ => "Failed to post data",
        };
        return action + ": " + Method.Method + " " + Address(mask) + ": " + Why;
    }

    public override string ToString() => $"{Method} {Uri}: {Status}, {End}{(Why.Length == 0 ? string.Empty : ", failed: " + Why)}";
}
