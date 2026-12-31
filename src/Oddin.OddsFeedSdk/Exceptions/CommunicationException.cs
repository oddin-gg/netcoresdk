using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace Oddin.OddsFeedSdk.Exceptions;

/// <summary>Exception when communicating with API</summary>
public class CommunicationException : SdkException
{
    [SuppressMessage("Design", "CA1051:Do not declare visible instance fields",
        Justification = "The public field from 1.1.39.")]
    public readonly string? Response;

    [SuppressMessage("Design", "CA1051:Do not declare visible instance fields",
        Justification = "The public field from 1.1.39.")]
    public readonly HttpStatusCode ResponseCode;

    public CommunicationException(string message)
        : base(message) =>
        Url = null;

    public CommunicationException(string message, string? url, Exception? innerException)
        : base(message, innerException) =>
        Url = url;

    public CommunicationException(string message, string? url, HttpStatusCode responseCode, Exception? innerException)
        : base(message, innerException)
    {
        Url = url;
        ResponseCode = responseCode;
    }

    public CommunicationException(
        string message,
        string? url,
        HttpStatusCode responseCode,
        string? response,
        Exception? innerException)
        : base(message, innerException)
    {
        Url = url;
        ResponseCode = responseCode;
        Response = response;
    }

    public string? Url { get; }

    public override string ToString()
        => $"Url={Url}|ResponseCode={ResponseCode}|Response={Response}";
}
