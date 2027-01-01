using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>Seeded failures, losses and resets over reconnect and reopen; then the broker is well again.</summary>
public class BrokerTransportReconnectChaosTest : LossTests
{
    private const int SessionCount = 3;

    private static readonly string[] Steps =
    [
        FakeBroker.ConnectStep, FakeBroker.OpenChannelStep, FakeBroker.DeleteQueueStep, FakeBroker.DeclareStep,
        FakeBroker.BindStep, FakeBroker.QosStep, FakeBroker.ConsumeStep, FakeBroker.CloseChannelStep,
    ];

    private readonly List<string> _trace = [];

    [Fact]
    public async Task ChaosOfReconnectsAndReopensKeepsTheInvariants()
    {
        var failures = new List<string>();
        var totals = new long[4];
        for (int seed = 1; seed <= 200 && failures.Count < 5; seed++)
        {
            var run = new BrokerTransportReconnectChaosTest();
            try
            {
                await run.RunAsync(seed, totals);
            }
            catch (Exception exception)
            {
                failures.Add(
                    "seed " + seed + ": " + exception.Message + "\n  " + string.Join("\n  ", run._trace.TakeLast(40)));
            }
        }

        TestContext.Current.SendDiagnosticMessage(
            $"reconnects {totals[0]}, lost told {totals[1]}, reopened told {totals[2]}, connects {totals[3]}");
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private string Describe() =>
        string.Join(
            "; ",
            _broker.Channels.Where(c => c.IsOpen).Select(c =>
                $"ch{c.Id} conn{c.Connection.Id} consuming={c.Consuming} keys={string.Join(",", c.Bindings)}"))
        + " / steps: " + string.Join(
            " ",
            _broker.Steps.Where(s => s.Channel is not null).GroupBy(s => s.Channel)
                .Where(g => _broker.Channels.Any(c => c.IsOpen && c.Id == g.Key))
                .Select(g => "ch" + g.Key + "[" + string.Join(",", g.Select(s => s.Name)) + "]"));

    private async Task RunAsync(int seed, long[] totals)
    {
        var random = new Random(seed);
        var events = new RecordingSessionEvents[SessionCount];
        var sessions = new BrokerSession[SessionCount];
        var closed = new bool[SessionCount];
        int declaredWithoutName = 0;
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromDays(1));
        for (int i = 0; i < SessionCount; i++)
        {
            events[i] = new RecordingSessionEvents();
            sessions[i] = transport.AddSession(["s" + i.ToString(CultureInfo.InvariantCulture)], events[i]);
        }

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        // Listeners that reset: one in eight of what they are told, some thirty times at most.
        var inside = new Random(seed * 31);
        int insideLeft = 30;
        void ResetInside()
        {
            if (insideLeft > 0 && inside.Next(8) == 0)
            {
                insideLeft--;
                sessions[inside.Next(SessionCount)].Reset();
            }
        }

        // At each up: the alive channel and every open session's were consumed on the newest connection.
        var early = new List<string>();
        _connectionEvents.OnEvent = text =>
        {
            if (text == "up")
            {
                IReadOnlyList<FakeStep> steps = _broker.Steps;
                int newest = _broker.Connections[^1].Id;
                var consumed = steps.Where(s => s.Name == FakeBroker.ConsumeStep && s.Connection == newest)
                    .Select(s => s.Channel).ToHashSet();
                var keys = steps.Where(s => s.Name == FakeBroker.BindStep && consumed.Contains(s.Channel))
                    .Select(s => s.Detail).ToHashSet();
                if (!keys.Contains("-.-.-.alive.#"))
                    early.Add("up without the alive channel on connection " + newest);
                for (int i = 0; i < SessionCount; i++)
                {
                    if (!closed[i] && !keys.Contains("s" + i.ToString(CultureInfo.InvariantCulture)))
                        early.Add($"up without s{i} on connection {newest}");
                }
            }

            ResetInside();
        };
        foreach (RecordingSessionEvents heard in events)
            heard.OnEvent = _ => ResetInside();

        for (int turn = 0; turn < 60; turn++)
        {
            int what = random.Next(12);
            string step = Steps[random.Next(Steps.Length)];
            // Every other seed has no connection loss in its second half, so a reopen is not
            // always covered up by a later reconnect.
            bool noMoreLosses = seed % 2 == 0 && turn >= 30;
            if (noMoreLosses && what == 0)
                what = 1;
            switch (what)
            {
                case 0:
                    _trace.Add($"{turn}: lose connection");
                    _broker.Connections[^1].LoseConnection();
                    break;
                case 1:
                    {
                        FakeBrokerChannel[] open = [.. _broker.Channels.Where(c => c.IsOpen)];
                        if (open.Length == 0)
                            break;
                        FakeBrokerChannel channel = open[random.Next(open.Length)];
                        bool cancel = random.Next(2) == 0;
                        _trace.Add($"{turn}: lose channel {channel.Id} {(cancel ? "consumer" : "channel")}");
                        if (cancel)
                            channel.CancelConsumer();
                        else
                            channel.LoseChannel();
                        break;
                    }

                case 2:
                    {
                        int s = random.Next(SessionCount);
                        _trace.Add($"{turn}: reset s{s}");
                        sessions[s].Reset();
                        break;
                    }

                case 3:
                    if (random.Next(8) == 0)
                    {
                        int s = random.Next(SessionCount);
                        _trace.Add($"{turn}: close s{s}");
                        closed[s] = true;
                        sessions[s].Close();
                    }

                    break;
                case 4 when step != FakeBroker.CloseChannelStep:
                    {
                        Failure kind = random.Next(8) switch
                        {
                            0 => Failure.Resources,
                            1 => Failure.Refused,
                            _ => Failure.Network,
                        };
                        // A channel opened by a step that then fails stays unused, by design: not scripted.
                        bool applied = random.Next(2) == 0 && step != FakeBroker.OpenChannelStep;
                        _trace.Add($"{turn}: script {step} fail {kind} applied={applied}");
                        BrokerException error = FakeBroker.BrokerError("chaos", kind);
                        if (applied && step == FakeBroker.DeclareStep)
                            declaredWithoutName++;
                        _broker.Script(step, applied ? StepScript.ApplyThenFail(error) : StepScript.Fail(error));
                        break;
                    }

                case 5:
                case 6:
                    {
                        Loss loss = (Loss)(1 + random.Next(noMoreLosses ? 2 : 3));
                        if (step is FakeBroker.CloseChannelStep)
                            break;
                        _trace.Add($"{turn}: script {step} then lose {loss}");
                        _broker.Script(step, StepScript.Pass.Then(loss));
                        break;
                    }

                case 7 when step != FakeBroker.CloseChannelStep:
                    _trace.Add($"{turn}: script {step} hold");
                    _broker.Script(step, StepScript.Hold());
                    break;
                case 8:
                    _trace.Add($"{turn}: release");
                    foreach (string held in Steps)
                        _broker.Release(held);
                    break;
                case 9:
                    if (_broker.Connections.Count > 1 && random.Next(3) == 0)
                    {
                        _trace.Add($"{turn}: late report of an old connection");
                        _broker.Connections[random.Next(_broker.Connections.Count - 1)].ReportLostLate();
                    }

                    break;
                default:
                    {
                        int millis = random.Next(5) == 0 ? 70_000 : random.Next(100, 5_000);
                        _trace.Add($"{turn}: advance {millis}");
                        _time.Advance(TimeSpan.FromMilliseconds(millis));
                        break;
                    }
            }

            int yields = random.Next(0, 200);
            for (int y = 0; y < yields; y++)
                await Task.Yield();
            Assert.True(_time.PendingTimers <= 2, $"{_time.PendingTimers} timers pending");
        }

        // The broker is well again and time moves on: what is left of the scripts is used up on the way.
        _trace.Add("heal");
        bool Healed()
        {
            if (!transport.AliveOpen || !transport.IsConnected || _connectionEvents.Events[^1] != "up")
                return false;
            for (int i = 0; i < SessionCount; i++)
            {
                if (closed[i])
                    continue;
                if (!sessions[i].IsOpen())
                    return false;
                // Open is seen before it is told.
                IReadOnlyList<string> heard = events[i].Events;
                if (heard.Count > 0 && heard[^1].StartsWith("lost:", StringComparison.Ordinal))
                    return false;
            }

            return _broker.OpenChannels == 1 + closed.Count(c => !c);
        }

        int calm = 0;
        int rounds = 0;
        while (calm < 30)
        {
            // The clock moves only when the transport waits for it: a slow loop thread is not outrun.
            await Wait.UntilAsync(
                () =>
                {
                    foreach (string held in Steps)
                        _broker.Release(held);
                    return Healed() || _time.PendingTimers > 0;
                },
                "a healed transport or a pending timer");
            if (Healed())
            {
                calm++;
            }
            else
            {
                calm = 0;
                _time.Advance(TimeSpan.FromSeconds(61));
            }

            // A spin of the loop thread's peers; no real time is waited.
            for (int y = 0; y < 100; y++)
                await Task.Yield();
            Assert.True(
                ++rounds < 20_000,
                "never healed: alive " + transport.AliveOpen + ", connected " + transport.IsConnected
                + ", sessions " + string.Join(",", sessions.Select((s, i) => closed[i] ? "closed" : s.IsOpen().ToString()))
                + ", channels " + _broker.OpenChannels + ", connections " + _broker.OpenConnections
                + ", timers " + _time.PendingTimers + ", open " + Describe() + ", events " + string.Join("|", _connectionEvents.Events.TakeLast(6)));
        }

        Assert.Empty(early);
        Assert.Equal(1, _broker.MaxOpenConnections);
        Assert.Equal(1, _broker.OpenConnections);
        Assert.True(_broker.MaxOpenChannels <= SessionCount + 1, $"{_broker.MaxOpenChannels} channels at once; open now {Describe()}");
        Assert.Empty(_broker.HeldAtTheNextConnect());
        Assert.True(
            // A session closed for good gets one try to delete its queue, by design.
            _broker.Queues.Count <= _broker.OpenChannels + declaredWithoutName + closed.Count(c => c),
            $"{_broker.Queues.Count} queues for {_broker.OpenChannels} channels, {declaredWithoutName} without a name");

        string told = string.Join(
            " ",
            _connectionEvents.Events.Select(e => e.Split(':')[0] switch
            {
                "connecting" => "c",
                "up" => "U",
                "down" => "D",
                "recovering" => "R",
                _ => "F",
            }));
        Assert.True(
            System.Text.RegularExpressions.Regex.IsMatch(told, "^c U( D( R)+ U)*$"),
            told + " | open " + Describe() + " | " + string.Join("|", _connectionEvents.Events.TakeLast(12))
            + " | waits " + string.Join(",", _connectionEvents.Waits) + " | steps "
            + string.Join(",", _broker.Steps.TakeLast(20).Select(s => s.Name + ":" + s.Connection + ":" + s.Channel)));
        Assert.Equal(transport.Reconnects, _connectionEvents.Events.Count(e => e == "up") - 1);

        for (int i = 0; i < SessionCount; i++)
        {
            long lastLost = 0;
            long lastReopened = 0;
            bool lostOpen = false;
            foreach (string text in events[i].Events)
            {
                long epoch = long.Parse(text.Split(':')[1], CultureInfo.InvariantCulture);
                if (text.StartsWith("lost:", StringComparison.Ordinal))
                {
                    totals[1]++;
                    Assert.True(
                        epoch > lastLost && epoch >= lastReopened,
                        $"s{i}: {string.Join(" ", events[i].Events)}");
                    lastLost = epoch;
                    lostOpen = true;
                }
                else
                {
                    totals[2]++;
                    Assert.True(
                        epoch > lastReopened && (!lostOpen || epoch > lastLost),
                        $"s{i}: {string.Join(" ", events[i].Events)}");
                    lastReopened = epoch;
                    lostOpen = false;
                }
            }

            if (!closed[i])
                Assert.False(lostOpen, $"s{i} was told lost and never reopened: {string.Join(" ", events[i].Events)}");
        }

        totals[0] += transport.Reconnects;
        totals[3] += _broker.StepCount(FakeBroker.ConnectStep);
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.ToString());
        int events0 = _connectionEvents.Events.Count;
        int[] sessionEvents = [.. events.Select(e => e.Events.Count)];
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(events0, _connectionEvents.Events.Count);
        Assert.Equal(sessionEvents, events.Select(e => e.Events.Count));
        // A timer of a wait that just ended is disposed right after its task completes.
        await Wait.UntilAsync(() => _time.PendingTimers == 0, "no timer is left after the close");
        Assert.True(_broker.OpenConnections == 0, "after the close: a connection is left");
        Assert.True(_broker.OpenChannels == 0, "after the close: a channel is left, " + Describe());
        Assert.True(transport.LoopTask!.IsCompleted);
    }
}
