using System.Globalization;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.Internal.Logging;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

public class TokenMaskTest
{
    private const string Special = "dummy-secret-7Qx9\"'\\%2f+/@";
    private const string Plain = "dummy-secret-7Qx9";
    private static readonly string[] Repeated = { @"\", "%5C", "%", "%25", "25", @"\""", @"\'", "&#92;", "&#0", "&" };
    private static readonly Regex BackslashUnit = new(
        @"\G(?:\\|%(?:25)*5C|&#0*92;|&#x0*5C;)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    [Theory]
    [InlineData(Special)]
    [InlineData(Plain)]
    [InlineData("dummy-secret-7Qx9?#[]")]
    [InlineData("dummy-secret-7Qx9.*+[](){}$^|")]
    [InlineData("dummy-secret-7Qx9%")]
    [InlineData("dummy-secret-7Qx9!+/")]
    [InlineData("dummy-secret-7Qx9\"'#|")]
    [InlineData("dummy-secret-7Qx9$=?^<\\")]
    [InlineData("dummy-secret-7Qx9%41%2541%5C%25x")]
    [InlineData("dummy-secret-7Qx9&<x>&")]
    [InlineData("%dummy-secret-7Qx9")]
    [InlineData("%%dummy-secret-7Qx9")]
    [InlineData("%41dummy-secret-7Qx9")]
    [InlineData("%5Cdummy-secret-7Qx9")]
    public void TextMasksEveryFormOfTheToken(string token)
    {
        var mask = new TokenMask(token);
        foreach (string form in TokenForms.Of(token))
        {
            string text = "before " + form + " after";
            string masked = mask.Text(text);
            Assert.Equal("before <access token> after", masked);
            Assert.Empty(TokenForms.In(masked, token));
        }
    }

    [Theory]
    [InlineData(@"\")]
    [InlineData(@"\\")]
    [InlineData(@"\\\")]
    [InlineData(@"\%")]
    public void TextMasksATokenThatStartsWithBackslashes(string start)
    {
        string token = start + Plain;
        var mask = new TokenMask(token);
        int k = token.TakeWhile(c => c == '\\').Count();
        foreach (string form in TokenForms.Of(token))
        {
            var units = new List<string>();
            Match match = BackslashUnit.Match(form);
            while (match.Success)
            {
                units.Add(match.Value);
                match = BackslashUnit.Match(form, match.Index + match.Length);
            }

            int n = units.Count;
            Assert.True(n >= k, $"the form '{form}' has {n} backslash units, the token has {k}");
            string expected = "before " + string.Concat(units.Take(n - k)) + "<access token> after";
            string masked = mask.Text("before " + form + " after");
            Assert.Equal(expected, masked);
            Assert.Empty(TokenForms.In(masked, token));
            if (form == token)
                Assert.Equal(k, n);
        }
    }

    [Fact]
    public void TextReturnsTheSameInstanceWhenItHoldsNoForm()
    {
        var mask = new TokenMask(Special);
        const string text = "nothing to hide";
        Assert.Same(text, mask.Text(text));
    }

    [Fact]
    public void TextMatchesTheHexDigitsOfAnEscapeInEitherCase()
    {
        var mask = new TokenMask(Special);
        string upper = Special.Replace("%2f", "%2F", StringComparison.Ordinal);
        Assert.Equal("<access token>", mask.Text(upper));
        Assert.Equal("<access token>", mask.Text(Uri.EscapeDataString(Special).Replace("%5C", "%5c", StringComparison.Ordinal)));
    }

    [Fact]
    public void TextMasksATokenThatAUriNormalised()
    {
        const string token = "dummy-secret-7Qx9%41%7E";
        string text = new Uri("https://host/?k=" + token).ToString();
        Assert.DoesNotContain(token, text);
        Assert.Equal("https://host/?k=<access token>", new TokenMask(token).Text(text));
    }

    [Theory]
    [InlineData("&#{0};")]
    [InlineData("&#00{0};")]
    [InlineData("&#x{0:x};")]
    [InlineData("&#x00{0:X};")]
    public void TextMasksATokenOfXmlReferencesOnly(string reference)
    {
        string text = string.Concat(Plain.Select(c => string.Format(CultureInfo.InvariantCulture, reference, (int)c)));
        Assert.Equal("a <access token> b", new TokenMask(Plain).Text("a " + text + " b"));
    }

    [Fact]
    public void TextKeepsWhatIsAroundTheToken()
    {
        var mask = new TokenMask(Plain);
        Assert.Equal(@"C:\<access token>\n%<access token>", mask.Text(@"C:\" + Plain + @"\n%" + Plain));
        Assert.Equal("dummy-secret-7Qx", mask.Text("dummy-secret-7Qx"));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("aB3-_.")]
    [InlineData("\"'\\%2f+/@")]
    [InlineData("\\")]
    [InlineData("%")]
    public void ALongTokenIsMaskedToo(string piece)
    {
        string token = Plain + string.Concat(Enumerable.Repeat(piece, 5_000 / piece.Length));
        var mask = new TokenMask(token);
        foreach (string form in TokenForms.Of(token))
            Assert.Equal("before <access token> after", mask.Text("before " + form + " after"));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(@"\\\\\\\\x")]
    [InlineData(@"""\'\""\'x")]
    [InlineData(@"a\""\\'%x")]
    [InlineData("%%%%25%%x")]
    [InlineData("%5C%5C%5C%5Cx")]
    public Task ALongRunOfWhatEncodersRepeatTakesNoLongerThanOtherText(string token)
        => Task.Run(
            () =>
            {
                var mask = new TokenMask(token);
                foreach (string unit in Repeated)
                {
                    string text = "a" + string.Concat(Enumerable.Repeat(unit, 100_000)) + "-";
                    Assert.Same(text, mask.Text(text));
                    text = "a%" + string.Concat(Enumerable.Repeat(unit, 100_000)) + "-";
                    Assert.Same(text, mask.Text(text));
                }
            },
            TestContext.Current.CancellationToken);

    [Fact]
    public void ExceptionReturnsNullForNullAndTheSameForACleanOne()
    {
        var mask = new TokenMask(Special);
        Assert.Null(mask.Exception(null));
        var clean = new InvalidOperationException("nothing to hide");
        Assert.Same(clean, mask.Exception(clean));
    }

    [Fact]
    public void ExceptionMasksMessageStackTraceToStringAndDropsTheInner()
    {
        var mask = new TokenMask(Special);
        Exception original;
        try
        {
            throw new InvalidOperationException("outer " + Special, new ArgumentException("inner " + Special));
        }
        catch (InvalidOperationException caught)
        {
            original = caught;
        }

        var masked = Assert.IsType<MaskedException>(mask.Exception(original));
        Assert.NotSame(original, masked);
        Assert.Null(masked.InnerException);
        Assert.Equal(mask.Text(original.Message), masked.Message);
        Assert.Equal(mask.Text(original.StackTrace!), masked.StackTrace);
        Assert.Equal(mask.Text(original.ToString()), masked.ToString());
        Assert.Empty(TokenForms.In(masked.Message, Special));
        Assert.Empty(TokenForms.In(masked.StackTrace!, Special));
        Assert.Empty(TokenForms.In(masked.ToString(), Special));
        Assert.Contains("<access token>", masked.Message);
        Assert.Contains("<access token>", masked.ToString());
    }

    [Fact]
    public void ExceptionMasksTheStackTraceItOverrides()
    {
        var mask = new TokenMask(Special);
        var original = new StackedException("message " + Special, "trace " + Special);
        var masked = Assert.IsType<MaskedException>(mask.Exception(original));
        Assert.Equal("trace <access token>", masked.StackTrace);
        Assert.Empty(TokenForms.In(masked.StackTrace!, Special));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExceptionFindsATokenTwoLevelsDeep(bool percentEncoded)
    {
        string form = percentEncoded ? Uri.EscapeDataString(Special) : Special;
        if (percentEncoded)
            Assert.DoesNotContain(Special, form, StringComparison.Ordinal);

        var mask = new TokenMask(Special);
        var exception = new CleanToStringException(
            "outer clean",
            new CleanAggregateException(
                new InvalidOperationException("clean child"),
                new InvalidOperationException("child " + form)));
        var masked = Assert.IsType<MaskedException>(mask.Exception(exception));
        Assert.Equal("outer clean", masked.Message);
        Assert.Equal("outer clean", masked.ToString());
        Assert.Null(masked.InnerException);
    }

    [Fact]
    public void AnExceptionWhoseStackTraceThrowsIsReplacedByItsTypeName()
    {
        var mask = new TokenMask(Special);
        string name = typeof(ThrowingStackTraceException).FullName!;

        var outside = Assert.IsType<MaskedException>(mask.Exception(new ThrowingStackTraceException()));
        Assert.Equal(name, outside.Message);
        Assert.Equal(name, outside.ToString());
        Assert.Null(outside.StackTrace);
        Assert.Null(outside.InnerException);

        var inner = Assert.IsType<MaskedException>(
            mask.Exception(new CleanToStringException("outer clean", new ThrowingStackTraceException())));
        Assert.Equal(name, inner.Message);
        Assert.Equal(name, inner.ToString());
        Assert.Null(inner.StackTrace);
        Assert.Null(inner.InnerException);
    }

    [Fact]
    public void ExceptionLooksAtInnerAndAggregateExceptions()
    {
        var mask = new TokenMask(Special);
        var outer = new CleanToStringException("outer clean", new InvalidOperationException("inner " + Special));
        var maskedOuter = Assert.IsType<MaskedException>(mask.Exception(outer));
        Assert.Empty(TokenForms.In(maskedOuter.Message, Special));
        Assert.Empty(TokenForms.In(maskedOuter.ToString(), Special));
        Assert.Null(maskedOuter.InnerException);

        var aggregate = new AggregateException("outer clean", new InvalidOperationException("inner " + Special));
        var maskedAggregate = Assert.IsType<MaskedException>(mask.Exception(aggregate));
        Assert.Empty(TokenForms.In(maskedAggregate.Message, Special));
        Assert.Empty(TokenForms.In(maskedAggregate.ToString(), Special));

        var cleanAggregate = new CleanAggregateException(
            new InvalidOperationException("first clean"),
            new InvalidOperationException("second " + Special));
        var maskedCleanAggregate = Assert.IsType<MaskedException>(mask.Exception(cleanAggregate));
        Assert.Empty(TokenForms.In(maskedCleanAggregate.ToString(), Special));
    }

    [Fact]
    public void ExceptionWhoseToStringOrMessageThrowsIsReplacedByItsTypeName()
    {
        var mask = new TokenMask(Special);
        var fromToString = Assert.IsType<MaskedException>(mask.Exception(new ThrowingToStringException()));
        Assert.Equal(typeof(ThrowingToStringException).FullName, fromToString.ToString());
        Assert.Equal(typeof(ThrowingToStringException).FullName, fromToString.Message);

        var fromMessage = Assert.IsType<MaskedException>(mask.Exception(new ThrowingMessageException()));
        Assert.Equal(typeof(ThrowingMessageException).FullName, fromMessage.ToString());
        Assert.Equal(typeof(ThrowingMessageException).FullName, fromMessage.Message);

        var withThrowingInner = new InvalidOperationException("outer clean", new ThrowingMessageException());
        var fromInner = Assert.IsType<MaskedException>(mask.Exception(withThrowingInner));
        Assert.Equal(typeof(ThrowingMessageException).FullName, fromInner.ToString());
    }

    [Fact]
    public void ValueLeavesNullPrimitivesDecimalEnumsTimeTypesAndGuidAsTheyAre()
    {
        var mask = new TokenMask(Special);
        Assert.Null(mask.Value(null));
        object[] values =
        {
            true,
            (byte)1,
            'c',
            1,
            1L,
            1.5,
            1.5m,
            DayOfWeek.Monday,
            new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc),
            new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
            TimeSpan.FromSeconds(1),
            new DateOnly(2026, 10, 1),
            new TimeOnly(12, 0),
            Guid.NewGuid()
        };
        foreach (object value in values)
        {
            Assert.Same(value, mask.Value(value));
        }
    }

    [Fact]
    public void ASimpleValueThatShowsTheTokenGoesOutAsMaskedText()
    {
        Assert.Equal("<access token>", new TokenMask("123456789012345678").Value(123456789012345678L));
        Assert.Equal("<access token>", new TokenMask(Guid.Empty.ToString()).Value(Guid.Empty));
    }

    [Theory]
    [InlineData("message")]
    [InlineData("trace")]
    [InlineData("text")]
    public void ATokenInOnePlaceOfOneExceptionIsEnoughToMask(string place)
    {
        var mask = new TokenMask(Special);
        var holding = new PartsException(place);
        Exception[] all =
        {
            holding,
            new CleanToStringException("clean", holding),
            new CleanAggregateException(new InvalidOperationException("clean"), holding)
        };
        foreach (Exception exception in all)
        {
            var masked = Assert.IsType<MaskedException>(mask.Exception(exception));
            Assert.Null(masked.InnerException);
            Assert.Empty(TokenForms.In(masked.Message + masked.StackTrace + masked, Special));
        }

        var clean = new PartsException("nowhere");
        Assert.Same(clean, mask.Exception(clean));
    }

    [Fact]
    public void ValueMasksStringsAndExceptions()
    {
        var mask = new TokenMask(Special);
        const string clean = "nothing to hide";
        Assert.Same(clean, mask.Value(clean));
        Assert.Equal("value <access token>", mask.Value("value " + Special));

        var exception = new InvalidOperationException("outer clean", new ArgumentException("inner " + Special));
        var masked = Assert.IsType<MaskedException>(mask.Value(exception));
        Assert.Empty(TokenForms.In(masked.ToString(), Special));
    }

    [Fact]
    public void AnObjectGoesOutOnlyAsItsMaskedText()
    {
        var mask = new TokenMask(Special);
        Assert.Equal("nothing to hide", mask.Value(new Rendered("nothing to hide")));
        Assert.Equal(typeof(string[]).FullName, mask.Value(new[] { Special }));
        Assert.Equal("value <access token>", mask.Value(new Rendered("value " + Special)));
    }

    [Fact]
    public void ValueReturnsTheTypeNameWhenToStringThrows()
    {
        var mask = new TokenMask(Special);
        Assert.Equal(typeof(ThrowingToString).FullName, mask.Value(new ThrowingToString()));
    }

    [Fact]
    public void AnEmptyTokenIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new TokenMask(""));
        Assert.Throws<ArgumentException>(() => new TokenMask(null!));
    }

    private sealed class CleanToStringException : Exception
    {
        internal CleanToStringException(string message, Exception inner)
            : base(message, inner)
        {
        }

        public override string ToString() => Message;
    }

    private sealed class StackedException : Exception
    {
        private readonly string _stackTrace;

        internal StackedException(string message, string stackTrace)
            : base(message) => _stackTrace = stackTrace;

        public override string? StackTrace => _stackTrace;
    }

    private sealed class CleanAggregateException : AggregateException
    {
        internal CleanAggregateException(params Exception[] inner)
            : base(inner)
        {
        }

        public override string Message => "clean";

        public override string ToString() => "clean";
    }

    private sealed class ThrowingToStringException : Exception
    {
        public override string ToString() => throw new InvalidOperationException("no");
    }

    private sealed class ThrowingMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("no");

        public override string ToString() => "clean";
    }

    private sealed class ThrowingStackTraceException : Exception
    {
        public override string? StackTrace => throw new InvalidOperationException("no");

        public override string Message => "clean";

        public override string ToString() => "clean";
    }

    /// <summary>An exception that shows the token in one place only.</summary>
    private sealed class PartsException : Exception
    {
        private readonly string _place;

        internal PartsException(string place) => _place = place;

        public override string Message => Part("message");

        public override string? StackTrace => Part("trace");

        public override string ToString() => Part("text");

        private string Part(string place) => place == _place ? place + " " + Special : "clean";
    }

    private sealed class Rendered
    {
        private readonly string _text;

        internal Rendered(string text) => _text = text;

        public override string ToString() => _text;
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("no");
    }
}
