using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// The access token as the SDK's log lines may not hold it: every form a quoting broker, a proxy or
/// the client library can render it in is replaced by <see cref="Token"/>. Immutable and safe from
/// any thread.
/// </summary>
internal sealed class TokenMask
{
    internal const string Token = "<access token>";

    private readonly Regex _forms;

    /// <param name="token">Visible ASCII characters only, as the configuration takes no others.</param>
    internal TokenMask(string token)
    {
        if (string.IsNullOrEmpty(token))
            throw new ArgumentException("The access token must not be empty.", nameof(token));
        _forms = AnyForm(token);
    }

    /// <summary>
    /// <paramref name="text"/> with every form of the token replaced by <see cref="Token"/>, or the same
    /// instance when it holds none. Java's <c>clean</c> with its fallbacks for tokens of a few letters is
    /// not ported: an issued token is long.
    /// </summary>
    internal string Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _forms.Replace(text, Token);
    }

    /// <summary>
    /// <paramref name="exception"/> itself when it shows no form of the token, nor any exception reachable
    /// through its inner and aggregate ones, in its message, its stack trace or its text; otherwise a
    /// <see cref="MaskedException"/> with those three of the outer one masked and without the inner ones.
    /// One that throws when it is asked is replaced by the name of its type.
    /// </summary>
    internal Exception? Exception(Exception? exception)
    {
        if (exception is null)
            return null;

        Shown? outer = null;
        bool holds = false;
        foreach (Exception each in Reachable(exception))
        {
            Shown shown;
            try
            {
                shown = new Shown(each.Message ?? string.Empty, each.StackTrace, each.ToString() ?? string.Empty);
            }
            catch (Exception)
            {
                string name = Text(TypeName(each.GetType()));
                return new MaskedException(name, null, name);
            }

            outer ??= shown;
            holds |= Holds(shown.Message) || Holds(shown.Text) || (shown.StackTrace is { } trace && Holds(trace));
        }

        if (!holds)
            return exception;
        return new MaskedException(
            Text(outer!.Message),
            outer.StackTrace is { } stackTrace ? Text(stackTrace) : null,
            Text(outer.Text));
    }

    /// <summary>
    /// The value of a log state pair, as the client's logger may see it: a number, a time or the like as
    /// it is when it does not show the token, an exception masked, anything else as its masked text. An
    /// object itself never goes out: a logger that looks into its properties or items would find what its
    /// text does not show.
    /// </summary>
    internal object? Value(object? value)
    {
        if (value is null)
            return null;
        if (value is Exception exception)
            return Exception(exception);

        string text;
        try
        {
            text = value.ToString() ?? string.Empty;
        }
        catch (Exception)
        {
            text = TypeName(value.GetType());
        }

        return IsSimple(value) && !Holds(text) ? value : Text(text);
    }

    private static bool IsSimple(object value)
    {
        Type type = value.GetType();
        if (type.IsPrimitive || type.IsEnum)
            return true;
        return value is decimal or Guid or DateTime or DateTimeOffset or TimeSpan or DateOnly or TimeOnly;
    }

    internal static string TypeName(Type type) => type.FullName ?? type.Name;

    private bool Holds(string text) => _forms.IsMatch(text);

    /// <summary>Every exception reachable from <paramref name="exception"/> through its inner and aggregate ones, itself first.</summary>
    internal static List<Exception> Reachable(Exception exception)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var all = new List<Exception>();
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        while (queue.Count > 0)
        {
            Exception next = queue.Dequeue();
            if (!seen.Add(next))
                continue;
            all.Add(next);
            if (next.InnerException is { } inner)
                queue.Enqueue(inner);
            if (next is AggregateException aggregate)
            {
                foreach (Exception each in aggregate.InnerExceptions)
                    queue.Enqueue(each);
            }
        }

        return all;
    }

    /// <summary>
    /// The token, each of its characters on its own in any of the ways an encoder writes it: as it is, after
    /// backslashes, as \uXXXX, percent-encoded, once or again, or as an XML reference (&amp;amp;, &amp;#38;,
    /// &amp;#x26;), the backslashes too; in either case.
    /// Which characters stay bare differs from encoder to encoder, and <see cref="Uri.ToString"/> mixes
    /// them, so a list of whole forms would always miss one. The longest way comes first, or a piece of it
    /// would be left behind. What may repeat never follows another repeat, and the pattern never starts
    /// with one, so a long run of backslashes costs one pass, not one from each of them. An escape %XX of
    /// the token itself stands for its character: a <see cref="Uri"/> may write it that way too.
    /// </summary>
    private static Regex AnyForm(string token)
    {
        token = Regex.Replace(
            token,
            "%(?:25)*([0-9A-Fa-f]{2})",
            escape => ((char)Convert.ToByte(escape.Groups[1].Value, 16)).ToString(),
            RegexOptions.CultureInvariant);
        const string percent = "(?:%|&#0*37;|&#x0*25;)";
        const string backslash = @"(?:\\|" + percent + "(?:25)*5C|&#0*92;|&#x0*5C;)";
        var pattern = new StringBuilder();
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            bool first = pattern.Length == 0;
            if (c == '\\')
            {
                int count = 1;
                while (i + 1 < token.Length && token[i + 1] == '\\')
                {
                    count++;
                    i++;
                }

                pattern.Append(CultureInfo.InvariantCulture, $"{backslash}{{{count}{(first ? "" : ",")}}}");
                continue;
            }

            string hex = ((int)c).ToString("X2", CultureInfo.InvariantCulture);
            bool afterBackslash = i > 0 && token[i - 1] == '\\';
            string repeat = first || afterBackslash ? "" : "+";
            string before = first || afterBackslash ? "" : backslash + "*";
            string named = XmlName(c) is { } name ? $"&{name};|" : "";
            pattern.Append(
                CultureInfo.InvariantCulture,
                $"(?:{backslash}{repeat}u00{hex}|{before}(?:{named}&#0*{(int)c};|&#x0*{hex};|{percent}(?:25)*{hex}|{Regex.Escape(c.ToString())}))");
        }

        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    private static string? XmlName(char c) => c switch
    {
        '&' => "amp",
        '<' => "lt",
        '>' => "gt",
        '"' => "quot",
        '\'' => "apos",
        _ => null,
    };

    /// <summary>What an exception shows of itself.</summary>
    private sealed record Shown(string Message, string? StackTrace, string Text);
}
