using System.Net;
using System.Text;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Xml;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// The layer above the transport for data calls: decodes the answer or throws what the clients of
/// 1.1.39 catch. The access token is never in an exception that leaves it.
/// </summary>
internal sealed class ApiReader
{
    /// <summary>The most of a body an exception shows as its response text.</summary>
    internal const int MaxResponseText = 1 << 20;

    private readonly RestTransport _transport;
    private readonly TokenMask _mask;
    private readonly LastSuccess _lastSuccess;

    internal ApiReader(RestTransport transport, FeedSettings settings, LastSuccess lastSuccess)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(lastSuccess);
        _transport = transport;
        _mask = new TokenMask(settings.AccessToken);
        _lastSuccess = lastSuccess;
    }

    /// <summary>Whether the transport is closed: a lock-free read.</summary>
    internal bool IsClosed => _transport.IsClosed;

    /// <summary>The transport's wall clock.</summary>
    internal TimeProvider Time => _transport.Time;

    /// <summary>GETs <paramref name="path"/> and decodes the answer as <typeparamref name="T"/>.</summary>
    internal async Task<T> GetAsync<T>(Pool pool, string path, CancellationToken cancellation)
        where T : class
    {
        var (_, decoded) = await ReadWithResultAsync<T>(pool, path, cancellation).ConfigureAwait(false);
        return decoded;
    }

    /// <summary>GETs <paramref name="path"/>, decodes the answer as <typeparamref name="T"/> and gives the answer too.</summary>
    internal async Task<(RestResult Result, T Decoded)> ReadWithResultAsync<T>(
        Pool pool,
        string path,
        CancellationToken cancellation)
        where T : class
    {
        var (result, decoded) = await ReadAsync<T>(pool, path, cancellation).ConfigureAwait(false);
        _lastSuccess.Record(result.AtMono);
        return (result, decoded);
    }

    /// <summary>
    /// GETs <paramref name="path"/>, decodes the answer as <typeparamref name="T"/> and gives the part
    /// <paramref name="part"/> picks, with the answer and the whole decoded object; throws when the answer
    /// has no such part. <paramref name="part"/> may throw an exception of its own, before the answer
    /// counts as a success.
    /// </summary>
    internal async Task<(RestResult Result, T Decoded, TPart Part)> ReadPartWithResultAsync<T, TPart>(
        Pool pool,
        string path,
        Func<T, TPart?> part,
        string partName,
        CancellationToken cancellation)
        where T : class
        where TPart : class
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(partName);
        var (result, decoded) = await ReadAsync<T>(pool, path, cancellation).ConfigureAwait(false);
        var selected = part(decoded);
        if (selected is null)
        {
            throw Failure(
                result,
                cancellation,
                "Failed to get data: the answer to " + result.Address(_mask) + " has no " + partName);
        }

        _lastSuccess.Record(result.AtMono);
        return (result, decoded, selected);
    }

    private async Task<(RestResult Result, T Decoded)> ReadAsync<T>(
        Pool pool,
        string path,
        CancellationToken cancellation)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(path);
        var result = await _transport
            .CallAsync(HttpMethod.Get, pool, path, idempotent: true, needsBody: true, cancellation)
            .ConfigureAwait(false);
        if (!result.Succeeded)
            throw Failure(result, cancellation, ApiErrorMessage(result));

        T decoded;
        try
        {
            decoded = RestDecoder.Decode<T>(result.Body);
        }
        catch (DecodeException exception)
        {
            throw Failure(
                result,
                cancellation,
                "Failed to get data: the answer to " + result.Address(_mask) + " could not be read",
                exception);
        }

        if (decoded is IResponseWithCode withCode
            && !string.Equals(withCode.response_code, "OK", StringComparison.Ordinal))
        {
            throw Failure(
                result,
                cancellation,
                "Not acceptable response code from API: " + (withCode.response_code ?? "null"));
        }

        return (result, decoded);
    }

    /// <summary>Sends a request without a body; gives the answer when the call succeeded.</summary>
    internal async Task<RestResult> SendAsync(
        HttpMethod method,
        Pool pool,
        string path,
        bool idempotent,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var result = await _transport
            .CallAsync(method, pool, path, idempotent, needsBody: false, cancellation)
            .ConfigureAwait(false);
        if (result.Succeeded)
        {
            _lastSuccess.Record(result.AtMono);
            return result;
        }

        throw Failure(result, cancellation, ApiErrorMessage(result));
    }

    /// <summary>
    /// Sends a request without a body and gives any answer that has a status: a refusal, and one whose rest was cut
    /// short by a cancellation or the close. Throws when the last request that was sent got no status; an
    /// earlier refusal says nothing then, as the repeated request may have been carried out.
    /// </summary>
    internal async Task<RestResult> SendForStatusAsync(
        HttpMethod method,
        Pool pool,
        string path,
        bool idempotent,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var result = await _transport
            .CallAsync(method, pool, path, idempotent, needsBody: false, cancellation)
            .ConfigureAwait(false);
        if (result.Succeeded)
            _lastSuccess.Record(result.AtMono);
        if (result.Status != 0)
            return result;
        throw Failure(result, cancellation);
    }

    /// <summary>
    /// The one place an exception leaves the reader: everything it shows has the access token masked.
    /// </summary>
    private Exception Failure(
        RestResult result,
        CancellationToken cancellation,
        string? message = null,
        Exception? inner = null)
    {
        var text = _mask.Text(message ?? result.FailureText(_mask));
        if (result.End == RestEnd.Cancelled)
            return new OperationCanceledException(text, cancellation);
        if (result.End == RestEnd.Closed)
            return new ObjectDisposedException(nameof(Feed), text);
        return new CommunicationException(
            text,
            _mask.Text(result.Uri.GetLeftPart(UriPartial.Path)),
            (HttpStatusCode)result.Status,
            _mask.Text(ResponseText(result.Body)),
            _mask.Exception(inner ?? result.Failure));
    }

    private static string? ApiErrorMessage(RestResult result)
    {
        if (result.Status is >= 200 and < 300 || result.Body.Length == 0)
            return null;
        errorResponse error;
        try
        {
            error = RestDecoder.Decode<errorResponse>(result.Body);
        }
        catch (DecodeException)
        {
            return null;
        }

        var message = error.message;
        var action = error.action;
        var hasMessage = !string.IsNullOrWhiteSpace(message);
        var hasAction = !string.IsNullOrWhiteSpace(action);
        if (hasMessage && hasAction)
            return message + " - " + action;
        if (hasMessage)
            return message;
        if (hasAction)
            return action;
        return null;
    }

    private static string ResponseText(byte[] body)
    {
        var length = Math.Min(body.Length, MaxResponseText);
        return Encoding.UTF8.GetString(body, 0, length);
    }
}
