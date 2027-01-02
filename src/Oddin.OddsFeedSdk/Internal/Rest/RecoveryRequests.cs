using System.Text;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>Sends the recovery requests to the REST API and turns each answer into a recovery outcome.</summary>
internal sealed class RecoveryRequests : IRecoveryRequests
{
    private const string RangeAnswer = "3 day range";
    private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromDays(7);

    private readonly RestTransport _transport;
    private readonly FeedSettings _settings;
    private readonly LastSuccess _lastSuccess;
    private readonly RestLog _log;
    private readonly TokenMask _mask;
    private readonly ApiReader _reader;

    internal RecoveryRequests(
        RestTransport transport,
        FeedSettings settings,
        LastSuccess lastSuccess,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(lastSuccess);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _transport = transport;
        _settings = settings;
        _lastSuccess = lastSuccess;
        _log = new RestLog(loggerFactory.CreateLogger(RestLog.Category));
        _mask = new TokenMask(settings.AccessToken);
        _reader = new ApiReader(transport, settings, lastSuccess);
    }

    public long LastSuccessAt => _lastSuccess.AtMono;

    public async Task CheckCredentialsAsync(CancellationToken cancellation)
    {
        await _reader
            .GetAsync<bookmakerDetail>(Pool.Producer, "/users/whoami", cancellation)
            .ConfigureAwait(false);
    }

    public async Task<RequestOutcome> SendAsync(IOutbox.Call call, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(call);
        var (pool, path) = RequestOf(call);
        var result = await _transport
            .CallAsync(HttpMethod.Post, pool, path, idempotent: true, needsBody: false, cancellation)
            .ConfigureAwait(false);

        var status = result.Status;
        if (result.Succeeded)
        {
            _lastSuccess.Record(result.AtMono);
            return new RequestOutcome.Accepted(status);
        }

        if (status is 401 or 403)
            return new RequestOutcome.CredentialsRejected(status, Message(result), result.AtMono);

        if (status == 429)
        {
            var wait = result.RetryAfter ?? TimeSpan.Zero;
            if (wait > LongestRetryAfter)
            {
                _log.RetryAfterIgnored(result.Headers!.GetValues("Retry-After").First());
                wait = TimeSpan.Zero;
            }

            var notBefore = result.AtMono + (long)Math.Ceiling(wait.TotalMilliseconds);
            return new RequestOutcome.RateLimited(status, Message(result), notBefore);
        }

        if (status == 404 && call is IOutbox.Call.Snapshot && HoldsRangeAnswer(result.Body))
            return new RequestOutcome.StartRejected(status, Message(result));

        return new RequestOutcome.Failed(status == 0 ? null : status, Message(result));
    }

    private (Pool Pool, string Path) RequestOf(IOutbox.Call call)
    {
        switch (call)
        {
            case IOutbox.Call.Snapshot snapshot:
                return (Pool.Producer, ApiPath.SnapshotRecoveryPath(
                    snapshot.Producer,
                    snapshot.RequestId,
                    _settings.NodeId,
                    snapshot.After?.ToUnixTimeMilliseconds()));
            case IOutbox.Call.Event recovery:
                return (Pool.Recovery, ApiPath.EventRecoveryPath(
                    recovery.Producer,
                    recovery.EventId,
                    recovery.RequestId,
                    _settings.NodeId,
                    recovery.Stateful));
            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, "unknown recovery call");
        }
    }

    internal static bool HoldsRangeAnswer(byte[] body) =>
        Encoding.UTF8.GetString(body).Contains(RangeAnswer, StringComparison.OrdinalIgnoreCase);

    private string Message(RestResult result) => _mask.Text(result.FailureText(_mask));
}
