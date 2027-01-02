using Oddin.OddsFeedSdk.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// What a log line shows of an exception and of a text: the access token is masked, an answer of the
/// server is kept on one line and cut to <see cref="MaxPieceLength"/> characters, and the text of the
/// line and its values are kept on one line without changing their length.
/// </summary>
internal sealed class LogMask
{
    /// <summary>The longest piece of an answer of the server shown in a log line.</summary>
    internal const int MaxPieceLength = 2048;

    private readonly TokenMask _mask;

    internal LogMask(TokenMask mask) => _mask = mask;

    /// <summary>
    /// <paramref name="text"/> with the token masked and every control character and line separator
    /// replaced by <c>?</c>, the length unchanged; a text with nothing to replace is returned as it is.
    /// </summary>
    internal string Text(string text) => Quoted.SingleLine(_mask.Text(text));

    /// <summary>
    /// The value of a log state pair as the client's logger may see it: an exception shortened as
    /// <see cref="Exception(Exception?)"/> does, a number, a time or the like as it is when it does
    /// not show the token, anything else as its masked text on one line.
    /// </summary>
    internal object? Value(object? value)
    {
        if (value is Exception exception)
            return Exception(exception);
        object? masked = _mask.Value(value);
        return masked is string text ? Quoted.SingleLine(text) : masked;
    }

    /// <summary>
    /// <paramref name="exception"/> as <see cref="TokenMask.Exception(Exception?)"/> gives it, except
    /// that the text and message of each <see cref="CommunicationException"/> reachable from it, and
    /// the message of every exception reachable from that one, are shown as
    /// <see cref="Quoted.Short(string, int)"/> of their masked text with <see cref="MaxPieceLength"/>:
    /// every occurrence of the raw piece in the outer exception's message and text is replaced by the
    /// short form before the whole is masked. Without a changed piece the result is that of
    /// <see cref="TokenMask.Exception(Exception?)"/> itself.
    /// </summary>
    internal Exception? Exception(Exception? exception)
    {
        if (exception is null)
            return null;

        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Exception each in TokenMask.Reachable(exception))
        {
            if (each is not CommunicationException communication)
                continue;

            string text;
            try
            {
                text = communication.ToString() ?? string.Empty;
            }
            catch (Exception)
            {
                return TypeName(communication);
            }

            Add(changed, text);
            // Reachable starts with the communication itself, so its message is collected here too.
            foreach (Exception inner in TokenMask.Reachable(communication))
            {
                string innerMessage;
                try
                {
                    innerMessage = inner.Message ?? string.Empty;
                }
                catch (Exception)
                {
                    return TypeName(inner);
                }

                Add(changed, innerMessage);
            }
        }

        if (changed.Count == 0)
            return _mask.Exception(exception);

        string outerMessage;
        string outerText;
        string? outerTrace;
        try
        {
            outerMessage = exception.Message ?? string.Empty;
            outerText = exception.ToString() ?? string.Empty;
            outerTrace = exception.StackTrace;
        }
        catch (Exception)
        {
            return TypeName(exception);
        }

        var pieces = changed.ToArray();
        Array.Sort(pieces, static (left, right) => right.Key.Length.CompareTo(left.Key.Length));
        foreach ((string raw, string shortForm) in pieces)
        {
            outerMessage = outerMessage.Replace(raw, shortForm, StringComparison.Ordinal);
            outerText = outerText.Replace(raw, shortForm, StringComparison.Ordinal);
        }

        return new MaskedException(
            _mask.Text(outerMessage),
            outerTrace is { } trace ? _mask.Text(trace) : null,
            _mask.Text(outerText));
    }

    private void Add(Dictionary<string, string> changed, string piece)
    {
        string masked = _mask.Text(piece);
        string shortForm = Quoted.Short(masked, MaxPieceLength);
        if (!string.Equals(shortForm, masked, StringComparison.Ordinal))
            changed[piece] = shortForm;
    }

    private MaskedException TypeName(Exception exception)
    {
        string name = _mask.Text(TokenMask.TypeName(exception.GetType()));
        return new MaskedException(name, null, name);
    }
}
