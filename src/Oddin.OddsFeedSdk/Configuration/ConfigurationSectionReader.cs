using System.Globalization;
using Microsoft.Extensions.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Configuration;

/// <summary>What a configuration section holds, read before anything is applied to a builder.</summary>
internal sealed record LoadedConfiguration(
    CultureInfo DefaultLocale,
    ExceptionHandlingStrategy ExceptionHandlingStrategy,
    int? SdkNodeId,
    int? HttpClientTimeout,
    int? MaxInactivitySeconds,
    int? MaxRecoveryExecutionMinutes,
    int? InitialSnapshotTimeInMinutes);

/// <summary>Reads the eight settings of the <c>Oddin</c> section by hand.</summary>
internal static class ConfigurationSectionReader
{
    private const string AccessTokenKey = "AccessToken";
    private const string DefaultLocaleKey = "DefaultLocale";
    private const string ExceptionHandlingStrategyKey = "ExceptionHandlingStrategy";
    private const string SdkNodeIdKey = "SdkNodeId";
    private const string HttpClientTimeoutKey = "HttpClientTimeout";
    private const string MaxInactivitySecondsKey = "MaxInactivitySeconds";
    private const string MaxRecoveryExecutionMinutesKey = "MaxRecoveryExecutionMinutes";
    private const string InitialSnapshotTimeInMinutesKey = "InitialSnapshotTimeInMinutes";

    private static readonly HashSet<string> KnownKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        AccessTokenKey,
        DefaultLocaleKey,
        ExceptionHandlingStrategyKey,
        SdkNodeIdKey,
        HttpClientTimeoutKey,
        MaxInactivitySecondsKey,
        MaxRecoveryExecutionMinutesKey,
        InitialSnapshotTimeInMinutesKey
    };

    internal static string? ReadAccessToken(IConfigurationSection section, string sectionName)
    {
        string? token = null;
        foreach (var child in section.GetChildren())
        {
            ValidateKey(child, sectionName);
            if (string.Equals(child.Key, AccessTokenKey, StringComparison.OrdinalIgnoreCase))
                token = EmptyToNull(child.Value);
        }

        return token;
    }

    internal static LoadedConfiguration Read(IConfigurationSection section, string sectionName)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren())
        {
            ValidateKey(child, sectionName);
            values[child.Key] = EmptyToNull(child.Value);
        }

        var defaultLocale = ReadDefaultLocale(Value(values, DefaultLocaleKey));
        var strategy = ReadStrategy(Value(values, ExceptionHandlingStrategyKey));
        var nodeId = ReadInt(Value(values, SdkNodeIdKey), SdkNodeIdKey);
        var httpClientTimeout = ReadInt(Value(values, HttpClientTimeoutKey), HttpClientTimeoutKey);
        var maxInactivitySeconds = ReadInt(Value(values, MaxInactivitySecondsKey), MaxInactivitySecondsKey);
        var maxRecoveryExecutionMinutes =
            ReadInt(Value(values, MaxRecoveryExecutionMinutesKey), MaxRecoveryExecutionMinutesKey);
        var initialSnapshotTimeInMinutes =
            ReadInt(Value(values, InitialSnapshotTimeInMinutesKey), InitialSnapshotTimeInMinutesKey);

        return new LoadedConfiguration(
            defaultLocale,
            strategy,
            nodeId,
            httpClientTimeout,
            maxInactivitySeconds,
            maxRecoveryExecutionMinutes,
            initialSnapshotTimeInMinutes);
    }

    private static void ValidateKey(IConfigurationSection child, string sectionName)
    {
        if (!KnownKeys.Contains(child.Key))
            throw new InvalidOperationException(
                $"Configuration key '{child.Key}' is not known in section '{sectionName}'; newer settings are set with SetOptions.");
        if (child.GetChildren().Any())
            throw new InvalidOperationException(
                $"Configuration key '{child.Key}' in section '{sectionName}' has children; newer settings are set with SetOptions.");
    }

    private static string? Value(Dictionary<string, string?> values, string key) =>
        values.TryGetValue(key, out var value) ? value : null;

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static CultureInfo ReadDefaultLocale(string? value)
    {
        if (value is null)
            return CultureInfo.GetCultureInfo("en");
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return CultureInfo.GetCultureInfo("en");
        try
        {
            return CultureInfo.GetCultureInfo(trimmed, predefinedOnly: true);
        }
        catch (CultureNotFoundException exception)
        {
            throw new InvalidOperationException(
                $"Configuration key '{DefaultLocaleKey}' has value '{value}' that cannot be read.", exception);
        }
    }

    private static ExceptionHandlingStrategy ReadStrategy(string? value)
    {
        if (value is null)
            return ExceptionHandlingStrategy.THROW;
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return ExceptionHandlingStrategy.THROW;
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException(
                $"Configuration key '{ExceptionHandlingStrategyKey}' has value '{value}' that cannot be read.");
        foreach (var name in Enum.GetNames<ExceptionHandlingStrategy>())
        {
            if (string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase))
                return Enum.Parse<ExceptionHandlingStrategy>(name);
        }

        throw new InvalidOperationException(
            $"Configuration key '{ExceptionHandlingStrategyKey}' has value '{value}' that cannot be read.");
    }

    private static int? ReadInt(string? value, string key)
    {
        if (value is null)
            return null;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new InvalidOperationException($"Configuration key '{key}' has value '{value}' that cannot be read.");
        return parsed;
    }
}
