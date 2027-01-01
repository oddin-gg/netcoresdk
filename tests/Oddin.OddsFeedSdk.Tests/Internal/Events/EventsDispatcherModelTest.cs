using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// The dispatcher beside a plain model of its two queues: the test lets one callback at a time
/// return, so every take and every tell has a known order.
/// </summary>
public class EventsDispatcherModelTest
{
    private static readonly URN Match = new("od:match:1");

    private readonly FeedClock _clock =
        FeedClock.Of(new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

    private sealed class Model
    {
        internal List<(string Key, string Name, string Text)> Control { get; } = [];

        internal Queue<string> Failures { get; } = new();

        internal long LossesDropped { get; private set; }

        internal long FailuresDropped { get; private set; }

        internal int Count => Control.Count + Failures.Count;

        internal void Add(string key, string name, string text)
        {
            if (key.StartsWith("slot", StringComparison.Ordinal))
            {
                Control.RemoveAll(e => e.Key == key);
            }

            Control.Add((key, name, text));
            if (key == "loss" && Control.Count(e => e.Key == "loss") > EventsDispatcher.LossCapacity)
            {
                Control.RemoveAt(Control.FindIndex(e => e.Key == "loss"));
                LossesDropped++;
            }
        }

        internal void Fail(string text)
        {
            Failures.Enqueue(text);
            if (Failures.Count > EventsDispatcher.FailureCapacity)
            {
                Failures.Dequeue();
                FailuresDropped++;
            }
        }

        internal (string Name, string Text) Take()
        {
            if (Control.Count > 0)
            {
                (_, string name, string text) = Control[0];
                Control.RemoveAt(0);
                return (name, text);
            }

            return ("CallbackFailed", Failures.Dequeue());
        }
    }

    private static string Text(params object[] parts)
        => string.Join(' ', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));

    private static string Status(IProducerStatusChange change)
        => Text("S", change.Producer.Id, change.Timestamps.Created, change.IsDown);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task EveryCallbackAndEveryCountMatchTheModel(int seed)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var random = new Random(seed);
        var entered = Channel.CreateUnbounded<string>();
        using var step = new SemaphoreSlim(0);
        bool throwing = false;
        var events = new GlobalEvents();

        void Heard(string text)
        {
            entered.Writer.TryWrite(text);
            step.Wait(token);
            if (Volatile.Read(ref throwing))
            {
                throw new InvalidOperationException(text);
            }
        }

        events.ProducerDown += (_, a) => Heard(Status(a.GetProducerStatusChange()));
        events.ProducerUp += (_, a) => Heard(Status(a.GetProducerStatusChange()));
        events.ProducerCauseChanged += (_, a) => Heard(Text("C", a.ProducerId, a.At.ToUnixTimeMilliseconds()));
        events.EventRecoveryCompleted += (_, a) => Heard(Text("E", a.GetRequestId()));
        events.Closed += (_, a) => Heard(Text("L", a.GetReason()));
        events.ReconnectingEnded += (_, a) => Heard(Text("F", a.Reason));
        events.CallbackFailed += (_, a) => Heard(Text("X", a.Callback, a.Exception.Message));

        var dispatcher = new EventsDispatcher(
            events, id => new TestProducer((int)id, "pre"), _clock, NullLogger.Instance);
        var model = new Model();
        long serial = 0;

        void Tell(bool bursts)
        {
            long n = ++serial;
            long producer = random.Next(1, 4);
            bool down = random.Next(2) == 0;
            switch (random.Next(bursts && random.Next(25) == 0 ? 8 : 6))
            {
                case 0:
                    dispatcher.ProducerStatus(
                        new ProducerStatusChange(producer, down, false, StatusCause.Unsubscribed, n));
                    model.Add(
                        Text("slot-s", producer), down ? "ProducerDown" : "ProducerUp", Text("S", producer, n, down));
                    break;
                case 1:
                    dispatcher.ProducerCause(
                        new ProducerStatusChange(producer, down, false, StatusCause.ChannelLost, n));
                    model.Add(Text("slot-c", producer), "ProducerCauseChanged", Text("C", producer, n));
                    break;
                case 2:
                    dispatcher.EventRecoveryCompleted(producer, Match, n);
                    model.Add("done", "EventRecoveryCompleted", Text("E", n));
                    break;
                case 3:
                    dispatcher.Down(Text("loss", n));
                    model.Add("loss", "Closed", Text("L", "loss", n));
                    break;
                case 4:
                    dispatcher.Fatal(Text("fatal", n), null);
                    model.Add("slot-f", "ReconnectingEnded", Text("F", "fatal", n));
                    break;
                case 5:
                    dispatcher.CallbackFailed("OnX", true, new InvalidOperationException(Text("m", n)), null);
                    model.Fail(Text("X", "OnX", "m", n));
                    break;
                case 6:
                    for (int i = 0; i < 1_100; i++)
                    {
                        long loss = ++serial;
                        dispatcher.Down(Text("loss", loss));
                        model.Add("loss", "Closed", Text("L", "loss", loss));
                    }

                    break;
                default:
                    for (int i = 0; i < 1_100; i++)
                    {
                        long failure = ++serial;
                        dispatcher.CallbackFailed("OnX", true, new InvalidOperationException(Text("m", failure)), null);
                        model.Fail(Text("X", "OnX", "m", failure));
                    }

                    break;
            }
        }

        async Task<(string Name, string Text)> NextAsync()
        {
            (string name, string expected) = model.Take();
            string actual = await entered.Reader.ReadAsync(token).AsTask().OrHang("a callback: " + expected);
            Assert.Equal(expected, actual);
            return (name, actual);
        }

        dispatcher.Start();
        try
        {
            Tell(bursts: false);
            (string Name, string Text) current = await NextAsync();
            for (int round = 0; round < 1_500; round++)
            {
                // some rounds tell more than is taken, some let the queues drain
                int tells = (round / 100) % 2 == 0 ? random.Next(0, 5) : random.Next(0, 2) * random.Next(0, 2);
                for (int i = 0; i < tells; i++)
                {
                    Tell(bursts: true);
                }

                Assert.Equal(model.Control.Count(e => e.Key == "done"), dispatcher.UndeliveredCompletions());
                Assert.Equal(model.Count, dispatcher.Queued);
                Assert.Equal(model.LossesDropped, dispatcher.DroppedLosses);
                Assert.Equal(model.FailuresDropped, dispatcher.FailuresDropped);

                bool fails = random.Next(4) == 0;
                Volatile.Write(ref throwing, fails);
                if (fails && current.Name != "CallbackFailed")
                {
                    model.Fail(Text("X", current.Name, current.Text));
                }

                bool empty = model.Count == 0;
                step.Release();
                if (empty)
                {
                    Tell(bursts: false);
                }

                current = await NextAsync();
                Volatile.Write(ref throwing, false);
            }
        }
        finally
        {
            dispatcher.Stop();
            step.Release();
            await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread).OrHang("the stop");
        }

        Assert.Equal(0, dispatcher.UndeliveredCompletions());
        Assert.Equal(0, dispatcher.Queued);
        // the run reached both bounds, so the drops were compared too
        Assert.True(model.LossesDropped > 0 && model.FailuresDropped > 0);
    }
}
