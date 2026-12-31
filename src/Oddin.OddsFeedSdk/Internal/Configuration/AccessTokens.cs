namespace Oddin.OddsFeedSdk.Internal.Configuration;

/// <summary>
/// The one home of the rule for an access token that HTTP can carry as a header value: a token is a
/// credential, so the rule is checked here, in words that never quote it.
/// </summary>
internal static class AccessTokens
{
    private const string InvalidMessage =
        "the access token must be one or more visible ASCII characters, without a space, a line break or any other control or non-ASCII character";

    /// <summary>One or more visible ASCII characters, U+0021 to U+007E: no space, no control or non-ASCII character.</summary>
    internal static bool IsVisibleAscii(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return false;
        foreach (var character in token)
        {
            if (character < '!' || character > '~')
                return false;
        }

        return true;
    }

    internal static string Validate(string? token, string paramName = "accessToken")
    {
        if (string.IsNullOrEmpty(token))
            throw new ArgumentException("Access Token cannot be a null or empty", paramName);
        if (!IsVisibleAscii(token))
            throw new ArgumentException(InvalidMessage);
        return token;
    }
}
