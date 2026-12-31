using System.Globalization;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

/// <summary>
/// Every form an access token can come back in from the broker, a proxy or the client library, for a
/// test to look for it in, made without the SDK's code and with the framework's encoders where one
/// gives the form: as it is, backslash-escaped for a string (once, and again for a string that quotes one), form-encoded,
/// percent-encoded with each set of bare characters, as System.Text.Json escapes it, as XML and
/// HTML escape it, and with a reference for each special character; in either case of the hex digits.
/// </summary>
internal static class TokenForms
{
    /// <summary>The start every token of the tests shares, so that a form that no list thought of is found too.</summary>
    internal const string Prefix = "dummy-secret-7Qx9";

    private const string User = "!$&'()*+,;=:";
    private static readonly string[] BareSets = { "", User, User + "@", User + "@/", User + "@/?#[]" };
    private static readonly Regex Escape = new("%[0-9A-Fa-f]{2}", RegexOptions.CultureInvariant);

    internal static IReadOnlyList<string> Of(string token)
    {
        var forms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string form)
        {
            if (seen.Add(form))
                forms.Add(form);
        }

        foreach (string text in new[] { token, Escaped(token), Escaped(Escaped(token)) })
        {
            Add(text);
            Add(FormEncoded(text));
            Add(WebUtility.UrlEncode(text));
            Add(HttpUtility.UrlEncode(text));
            foreach (string bare in BareSets)
                Add(PercentEncoded(text, bare));
        }

        string json = JsonEncodedText.Encode(token).ToString();
        Add(json);
        Add(JsonEncodedText.Encode(json).ToString());
        Add(JsonEncodedText.Encode(token, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
        Add(UrlEncoder.Default.Encode(token));
        string percent = Uri.EscapeDataString(token);
        Add(Uri.EscapeDataString(percent));
        // both of them show some of the escaped characters bare again
        Add(new Uri("https://host/?k=" + percent).ToString()["https://host/?k=".Length..]);
        Add(new UriBuilder("https", "host") { UserName = token }.ToString()["https://".Length..^"@host/".Length]);
        Add(SecurityElement.Escape(token));
        Add(WebUtility.HtmlEncode(token));
        Add(string.Concat(token.Select(c => char.IsAsciiLetterOrDigit(c) ? $"{c}" : $"&#{(int)c};")));
        Add(string.Concat(token.Select(c => char.IsAsciiLetterOrDigit(c) ? $"{c}" : $"&#x{(int)c:X4};")));
        foreach (string form in forms.ToArray())
            Add(LowerHex(form));
        return forms;
    }

    /// <summary>The forms, and the shared start, that <paramref name="text"/> holds: what must be none.</summary>
    internal static IReadOnlyList<string> In(string text, string token)
    {
        var found = new List<string>();
        foreach (string form in Of(token))
        {
            if (text.Contains(form, StringComparison.Ordinal))
                found.Add(form);
        }

        if (text.Contains(Prefix, StringComparison.Ordinal))
            found.Add(Prefix);
        return found;
    }

    /// <summary>Every exception reachable from this one, by its inner ones and its aggregate ones, itself first.</summary>
    internal static IReadOnlyList<Exception> Reachable(Exception exception)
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

    private static string Escaped(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);

    /// <summary>The form of a query, where a space is a plus and a plus is %2B.</summary>
    private static string FormEncoded(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var encoded = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            char c = (char)b;
            if (c < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '*' or ' '))
                encoded.Append(c == ' ' ? '+' : c);
            else
                encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return encoded.ToString();
    }

    /// <summary>Every byte but an unreserved character and those of <paramref name="bare"/> as %XX.</summary>
    private static string PercentEncoded(string text, string bare)
    {
        string encoded = Uri.EscapeDataString(text);
        if (bare.Length == 0)
            return encoded;
        return Escape.Replace(encoded, match =>
        {
            char c = (char)Convert.ToInt32(match.Value[1..], 16);
            return c < 0x80 && bare.Contains(c) ? c.ToString() : match.Value;
        });
    }

    private static string LowerHex(string form)
        => Escape.Replace(form, match => match.Value.ToLowerInvariant());
}
