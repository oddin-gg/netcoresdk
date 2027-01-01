using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What the transport does when its connection is lost: backoff, reconnect, and giving up after refusals.</summary>
internal sealed partial class BrokerTransport
{
    private async Task<TransportCloseReport> SteadyLoopAsync(
        ConnectionState state,
        string virtualHost,
        CancellationToken token)
    {
        while (true)
        {
            ClearWake();
            if (IsClosed)
            {
                _closeReport = await TeardownAsync(state).ConfigureAwait(false);
                return _closeReport;
            }

            if (state.Lost)
            {
                TransportCloseReport? ended = await ReconnectAsync(state, virtualHost, token).ConfigureAwait(false);
                if (ended is not null)
                    return ended;
                state = CurrentState!;
                continue;
            }

            if (token.IsCancellationRequested)
            {
                _closeReport = await TeardownAsync(state).ConfigureAwait(false);
                return _closeReport;
            }

            bool worked = await DoOneStepAsync(state, token).ConfigureAwait(false);
            if (!worked)
                await WaitForWakeOrDueAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the connection again after its loss, with backoff, and opens every channel on it. Returns
    /// null once a connection is up and its channels are open; otherwise the report of the close or the
    /// end after refusals.
    /// </summary>
    private async Task<TransportCloseReport?> ReconnectAsync(
        ConnectionState lostState,
        string virtualHost,
        CancellationToken token)
    {
        BrokerFailure? loss = lostState.Loss;
        string reason = _mask.Text(loss?.Reason ?? "the connection was lost");
        TellDown(reason);
        _closeReport = await TeardownAsync(lostState).ConfigureAwait(false);
        ResetChannelsForReconnect();

        Failure failure = loss?.Kind ?? Failure.Network;
        BrokerFailure? cause = loss;
        int attempt = 1;
        while (true)
        {
            if (IsClosed || token.IsCancellationRequested)
                return await TeardownAsync(CurrentState).ConfigureAwait(false);

            if (failure == Failure.Refused && _refusals.RefusedTooOften())
            {
                string observed = _refusals.Count.ToString(CultureInfo.InvariantCulture)
                    + " times over "
                    + ((long)_refusals.Span.TotalSeconds).ToString(CultureInfo.InvariantCulture)
                    + " s";
                string refusedReason = cause?.Reason ?? "the login was refused";
                string fatalReason = _mask.Text("the broker refused the login " + observed + ": " + refusedReason);
                Exception? fatalCause = cause is null ? null : MaskedCause(cause);
                if (TellEvent("fatal", () => _connectionEvents.Fatal(fatalReason, fatalCause)))
                    _hasFailed = true;
                await WaitForCloseAsync(token).ConfigureAwait(false);
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            }

            TimeSpan wait = failure == Failure.Resources ? _resourceBackoff : Backoff(attempt);
            string why = _mask.Text(cause?.Reason ?? "the connection was lost");
            if (!TellEvent("recovering", () => _connectionEvents.Recovering(attempt, wait, why)))
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            if (await PauseAsync(wait, token).ConfigureAwait(false))
                return await TeardownAsync(CurrentState).ConfigureAwait(false);

            ConnectionState state = NewState();
            IBrokerConnection connection;
            try
            {
                connection = await _connector.ConnectAsync(virtualHost, state.Listener, token).ConfigureAwait(false);
                state.SetConnection(connection);
            }
            catch (OperationCanceledException) when (IsClosed || token.IsCancellationRequested)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                BrokerFailure failed = FailureOf(exception);
                failure = failed.Kind;
                cause = failed;
                attempt++;
                continue;
            }

            if (IsClosed || token.IsCancellationRequested)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            }

            OpenOutcome? openFailure = null;
            foreach (ChannelEntry entry in AllEntries())
            {
                if (IsClosed || token.IsCancellationRequested || state.Lost)
                {
                    openFailure = new OpenOutcome(
                        IsClosed ? OpenKind.Closed
                        : token.IsCancellationRequested ? OpenKind.Cancelled
                        : OpenKind.ConnectionLost);
                    break;
                }

                openFailure = await OpenChannelForConnectAsync(entry, state, token).ConfigureAwait(false);
                if (openFailure is not null)
                    break;
            }

            if (openFailure is not null)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                if (IsClosed || token.IsCancellationRequested)
                    return await TeardownAsync(CurrentState).ConfigureAwait(false);
                if (state.Lost)
                {
                    failure = state.Loss?.Kind ?? Failure.Network;
                    cause = state.Loss;
                }
                else if (openFailure.Value.Kind == OpenKind.Failed && openFailure.Value.Error is { } error)
                {
                    BrokerFailure failed = FailureOf(error);
                    failure = failed.Kind;
                    cause = failed;
                }
                else
                {
                    failure = Failure.Network;
                    cause = new BrokerFailure(Failure.Network, 0, "the connection was lost", null);
                }

                attempt++;
                continue;
            }

            if (IsClosed || token.IsCancellationRequested)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            }

            _refusals.Clear();
            Interlocked.Increment(ref _reconnects);
            if (!TellEvent("up", _connectionEvents.Up) || IsClosed)
            {
                await TeardownAsync(state).ConfigureAwait(false);
                return await TeardownAsync(CurrentState).ConfigureAwait(false);
            }

            _downTold = false;
            if (state.Lost)
            {
                // lost between the last channel and up: up, then down, and the backoff starts again
                string again = _mask.Text(state.Loss?.Reason ?? "the connection was lost again as it came up");
                TellDown(again);
                _closeReport = await TeardownAsync(state).ConfigureAwait(false);
                ResetChannelsForReconnect();
                failure = Failure.Network;
                cause = state.Loss
                    ?? new BrokerFailure(Failure.Network, 0, "the connection was lost again as it came up", null);
                attempt = 1;
                continue;
            }

            return null;
        }
    }

    private async Task<OpenOutcome?> OpenChannelForConnectAsync(
        ChannelEntry entry,
        ConnectionState state,
        CancellationToken token)
    {
        while (true)
        {
            if (IsClosed)
                return new OpenOutcome(OpenKind.Closed);
            if (token.IsCancellationRequested)
                return new OpenOutcome(OpenKind.Cancelled);
            if (state.Lost)
                return new OpenOutcome(OpenKind.ConnectionLost);
            if (IsClosedForGood(entry))
                return null;
            long epoch = BeginOpen(entry);
            if (epoch == 0)
                return null;
            OpenOutcome outcome = await OpenChannelAsync(entry, epoch, connectOpen: true, state, token, CancellationToken.None)
                .ConfigureAwait(false);
            switch (outcome.Kind)
            {
                case OpenKind.Opened:
                    return null;
                case OpenKind.EpochMoved:
                    if (IsClosedForGood(entry))
                        return null;
                    continue;
                case OpenKind.Closed:
                case OpenKind.Cancelled:
                case OpenKind.ConnectionLost:
                case OpenKind.Failed:
                    return outcome;
                default:
                    throw new InvalidOperationException("unknown open outcome");
            }
        }
    }

    /// <summary>A lost connection's channels are opened again by the reconnect, each with a fresh streak.</summary>
    private void ResetChannelsForReconnect()
    {
        foreach (ChannelEntry entry in AllEntries())
        {
            lock (entry.Gate)
            {
                entry.OpenWanted = false;
                entry.DueAtMono = 0;
                entry.FailedReopens = 0;
                entry.StreakCount = 0;
                entry.StreakSinceMono = 0;
                entry.StreakLast = null;
                entry.StreakOn = null;
            }
        }
    }

    private async Task WaitForWakeOrDueAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;
        long? due = EarliestDue();
        if (due is null)
        {
            await WaitForWakeAsync(token).ConfigureAwait(false);
            return;
        }

        long remaining = due.Value - _clock.MonoMillis();
        if (remaining <= 0)
            return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task delay = Task.Delay(TimeSpan.FromMilliseconds(remaining), _clock.Wall(), cts.Token);
        Task<bool> wake = _wake.Reader.WaitToReadAsync(cts.Token).AsTask();
        _ = await Task.WhenAny(delay, wake).ConfigureAwait(false);
        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await delay.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await wake.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private long? EarliestDue()
    {
        long? earliest = null;
        foreach (ChannelEntry entry in AllEntries())
        {
            lock (entry.Gate)
            {
                if (entry.OpenWanted && entry.Current is null && !entry.ClosedForGood && entry.Epoch > 0
                    && entry.Retired.Count == 0)
                {
                    if (earliest is null || entry.DueAtMono < earliest.Value)
                        earliest = entry.DueAtMono;
                }
            }
        }

        return earliest;
    }

    /// <summary>Waits this long, or until the loop's token ends; true when it ended.</summary>
    private async Task<bool> PauseAsync(TimeSpan wait, CancellationToken token)
    {
        if (token.IsCancellationRequested || IsClosed)
            return true;
        try
        {
            await Task.Delay(wait, _clock.Wall(), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return true;
        }

        return IsClosed || token.IsCancellationRequested;
    }

    /// <summary>1 s doubling to 30 s, times a factor of 0.7 to 1.3.</summary>
    private TimeSpan Backoff(int attempt)
    {
        long first = _firstBackoff.Ticks;
        long capped = Math.Min(_maxBackoff.Ticks, first << Math.Min(Math.Max(attempt - 1, 0), 20));
        double factor = 0.7 + (0.6 * _random());
        return TimeSpan.FromTicks((long)(capped * factor));
    }

    private long BackoffMillis(int attempt)
    {
        TimeSpan wait = Backoff(attempt);
        return (long)Math.Ceiling(wait.TotalMilliseconds);
    }

    private BrokerFailure FailureOf(Exception exception) =>
        exception is BrokerException broker ? broker.Failure : Failures.FromException(exception, _mask);

    private Exception MaskedCause(BrokerFailure cause)
    {
        Exception source = cause.Exception is { } inner
            ? inner
            : new BrokerException(cause, timedOut: false, connectionLost: false);
        return _mask.Exception(source) ?? source;
    }
}
