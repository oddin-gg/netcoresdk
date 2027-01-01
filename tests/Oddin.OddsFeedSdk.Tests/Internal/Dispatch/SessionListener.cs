using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// Records the session's callbacks; can be told to read or throw in some of them. The raw event is
/// 1.1.39's raw callback, so it is recorded in the same call list as the typed callbacks.
/// </summary>
internal sealed class SessionListener
{
    private readonly object _gate = new();
    private readonly List<Received> _messages = new();
    private readonly List<UnparsableMessageEventArgs> _unparsable = new();
    private readonly List<string> _calls = new();
    private readonly List<string> _rawCalls = new();
    private readonly List<string> _rawBodies = new();
    private readonly List<object?> _read = new();

    internal Action<IOddsChange<ISportEvent>> OnOdds { get; set; } = _ => { };

    internal Action<IFixtureChange<ISportEvent>> OnFixture { get; set; } = _ => { };

    /// <summary>Runs inside the raw callback, after its call is recorded.</summary>
    internal Action? OnRaw { get; set; }

    /// <summary>The raw callback that throws, if one does.</summary>
    internal string? ThrowingRaw { get; set; }

    internal IReadOnlyList<Received> Messages
    {
        get
        {
            lock (_gate)
            {
                return [.. _messages];
            }
        }
    }

    internal IReadOnlyList<UnparsableMessageEventArgs> Unparsable
    {
        get
        {
            lock (_gate)
            {
                return [.. _unparsable];
            }
        }
    }

    /// <summary>The raw and typed calls in the order they were made.</summary>
    internal IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    internal IReadOnlyList<string> RawCalls
    {
        get
        {
            lock (_gate)
            {
                return [.. _rawCalls];
            }
        }
    }

    internal IReadOnlyList<string> RawBodies
    {
        get
        {
            lock (_gate)
            {
                return [.. _rawBodies];
            }
        }
    }

    internal IReadOnlyList<object?> Read
    {
        get
        {
            lock (_gate)
            {
                return [.. _read];
            }
        }
    }

    internal void AddRead(object? value)
    {
        lock (_gate)
        {
            _read.Add(value);
        }
    }

    internal void ClearCalls()
    {
        lock (_gate)
        {
            _calls.Clear();
            _rawCalls.Clear();
            _rawBodies.Clear();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _messages.Clear();
            _unparsable.Clear();
            _calls.Clear();
            _rawCalls.Clear();
            _rawBodies.Clear();
            _read.Clear();
        }
    }

    internal void Attach(OddsFeedSession session)
    {
        session.OnRawFeedMessageReceived += (_, args) =>
        {
            string call = "OnRawFeedMessageReceived " + args.MessageType + " " + args.MessageInterest.Name + " "
                + args.MessageRoutingKey;
            lock (_gate)
            {
                _calls.Add(call);
                _rawCalls.Add(call);
                _rawBodies.Add(args.GetRawMessage() ?? string.Empty);
            }

            if (string.Equals(ThrowingRaw, "OnRawFeedMessageReceived", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the client's bug in OnRawFeedMessageReceived");
            }

            OnRaw?.Invoke();
        };
        session.OnUnparsableMessageReceived += (_, args) =>
        {
            lock (_gate)
            {
                _unparsable.Add(args);
            }
        };
        session.OnOddsChange += (sender, args) =>
        {
            IOddsChange<ISportEvent> message = args.GetOddsChange();
            Heard("OnOddsChange", sender, message);
            OnOdds(message);
        };
        session.OnBetStop += (sender, args) => Heard("OnBetStop", sender, args.GetBetStop());
        session.OnBetSettlement += (sender, args) =>
            Heard("OnBetSettlement", sender, args.GetBetSettlement());
        session.OnRollbackBetSettlement += (sender, args) =>
            Heard("OnRollbackBetSettlement", sender, args.GetRollbackBetSettlement());
        session.OnRollbackBetCancel += (sender, args) =>
            Heard("OnRollbackBetCancel", sender, args.GetRollbackBetCancel());
        session.OnBetCancel += (sender, args) => Heard("OnBetCancel", sender, args.GetBetCancel());
        session.OnFixtureChange += (sender, args) =>
        {
            IFixtureChange<ISportEvent> message = args.GetFixtureChange();
            Heard("OnFixtureChange", sender, message);
            OnFixture(message);
        };
    }

    private void Heard(string callback, object? sender, object? message)
    {
        lock (_gate)
        {
            _messages.Add(new Received(callback, sender as IOddsFeedSession, message, sender));
            _calls.Add(callback);
        }
    }

    /// <summary>One callback, with what it got.</summary>
    internal sealed record Received(string Callback, IOddsFeedSession? Session, object? Message, object? Sender);
}
