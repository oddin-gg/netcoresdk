using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>
/// The feed options new in 2.0. A null duration is computed when the feed is built: from the HTTP timeout, or from
/// <see cref="FutureStampMargin"/> for the timely message age.
/// </summary>
public sealed record FeedOptions
{
    private long _maxMatchCacheSize = FeedOptionDefaults.MaxMatchCacheSize;
    private long _maxFixtureCacheSize = FeedOptionDefaults.MaxFixtureCacheSize;
    private long _maxCompetitorCacheSize = FeedOptionDefaults.MaxCompetitorCacheSize;
    private long _maxPlayerCacheSize = FeedOptionDefaults.MaxPlayerCacheSize;
    private int _restConcurrencyLimit = FeedOptionDefaults.RestConcurrencyLimit;
    private TimeSpan? _startupTimeout;
    private int _amqpPrefetch = FeedOptionDefaults.AmqpPrefetch;
    private int _maxMessageSize = FeedOptionDefaults.MaxMessageSize;
    private TimeSpan _shutdownTimeout = FeedOptionDefaults.ShutdownTimeout;
    private TimeSpan _staleMessageLimit = FeedOptionDefaults.StaleMessageLimit;
    private TimeSpan _staleMessageWindow = FeedOptionDefaults.StaleMessageWindow;
    private string _exchangeName = FeedOptionDefaults.ExchangeName;
    private string _replayExchangeName = FeedOptionDefaults.ReplayExchangeName;
    private bool _apiCallLogging;
    private TimeSpan _catalogStaleLimit = FeedOptionDefaults.CatalogStaleLimit;
    private TimeSpan? _callbackStallLimit;
    private TimeSpan? _queueStallLimit;
    private TimeSpan _watchdogInterval = FeedOptionDefaults.WatchdogInterval;
    private TimeSpan _connectionDownLimit = FeedOptionDefaults.ConnectionDownLimit;
    private IReadOnlyList<CultureInfo> _preloadLocales = new PreloadLocalesList(Array.Empty<CultureInfo>());
    private IReadOnlyList<X509Certificate2>? _messagingTrustedCertificates;
    private bool _eagerEntityPreload;
    private TimeSpan _futureStampMargin = FeedOptionDefaults.FutureStampMargin;
    private TimeSpan? _timelyMessageAge;

    /// <summary>Most matches kept in memory. Default 10 000; values under 1 are stored as 1.</summary>
    public long MaxMatchCacheSize
    {
        get => _maxMatchCacheSize;
        init => _maxMatchCacheSize = value < 1 ? 1 : value;
    }

    /// <summary>Most fixtures kept in memory. Default 10 000; values under 1 are stored as 1.</summary>
    public long MaxFixtureCacheSize
    {
        get => _maxFixtureCacheSize;
        init => _maxFixtureCacheSize = value < 1 ? 1 : value;
    }

    /// <summary>Most competitors kept in memory. Default 20 000; values under 1 are stored as 1.</summary>
    public long MaxCompetitorCacheSize
    {
        get => _maxCompetitorCacheSize;
        init => _maxCompetitorCacheSize = value < 1 ? 1 : value;
    }

    /// <summary>Most players kept in memory. Default 50 000; values under 1 are stored as 1.</summary>
    public long MaxPlayerCacheSize
    {
        get => _maxPlayerCacheSize;
        init => _maxPlayerCacheSize = value < 1 ? 1 : value;
    }

    /// <summary>The most entity requests in flight at once. Default 16; at least 1.</summary>
    public int RestConcurrencyLimit
    {
        get => _restConcurrencyLimit;
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(RestConcurrencyLimit),
                    $"REST concurrency limit must be at least 1, was {value}");
            _restConcurrencyLimit = value;
        }
    }

    /// <summary>
    /// How long opening the feed keeps trying the API before it fails. Default null, which means three times the HTTP
    /// timeout; when set, positive.
    /// </summary>
    public TimeSpan? StartupTimeout
    {
        get => _startupTimeout;
        init
        {
            if (value is { } timeout)
                Positive(timeout, "startup timeout", nameof(StartupTimeout));
            _startupTimeout = value;
        }
    }

    /// <summary>How many unacknowledged messages the broker hands each session. Default 200; 1 to 10 000.</summary>
    public int AmqpPrefetch
    {
        get => _amqpPrefetch;
        init
        {
            if (value < 1 || value > FeedOptionDefaults.MaxAmqpPrefetch)
                throw new ArgumentOutOfRangeException(nameof(AmqpPrefetch),
                    $"AMQP prefetch must be 1 to {FeedOptionDefaults.MaxAmqpPrefetch}, was {value}");
            _amqpPrefetch = value;
        }
    }

    /// <summary>
    /// The largest message body decoded, in bytes. Default 1 048 576 (1 MiB); at least 1. Over 127 MiB the client
    /// library's own limit of 128 MiB applies.
    /// </summary>
    public int MaxMessageSize
    {
        get => _maxMessageSize;
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxMessageSize),
                    $"maximum message size must be at least 1 byte, was {value}");
            _maxMessageSize = value;
        }
    }

    /// <summary>How long closing the feed waits for its threads. Default 5 s; positive and at most an hour.</summary>
    public TimeSpan ShutdownTimeout
    {
        get => _shutdownTimeout;
        init => _shutdownTimeout = PositiveAtMost(value, FeedOptionDefaults.MaxShutdownTimeout, "shutdown timeout",
            nameof(ShutdownTimeout));
    }

    /// <summary>
    /// How old live messages may be before the safety net counts them stale. Default 2 min; more than 10 s and at most
    /// a day.
    /// </summary>
    public TimeSpan StaleMessageLimit
    {
        get => _staleMessageLimit;
        init
        {
            var alives = TimeSpan.FromSeconds(FeedOptionDefaults.AliveIntervalSeconds);
            if (value <= alives)
                throw new ArgumentOutOfRangeException(nameof(StaleMessageLimit),
                    $"stale-message limit must be more than the {FeedOptionDefaults.AliveIntervalSeconds} seconds between a producer's alives, was {value}");
            _staleMessageLimit = AtMost(value, FeedOptionDefaults.MaxStaleMessageDuration, "stale-message limit",
                nameof(StaleMessageLimit));
        }
    }

    /// <summary>
    /// How long live messages must stay stale before the safety net acts. Default 1 min; at least a second and at most
    /// a day.
    /// </summary>
    public TimeSpan StaleMessageWindow
    {
        get => _staleMessageWindow;
        init
        {
            if (value < FeedOptionDefaults.RecoveryTick)
                throw new ArgumentOutOfRangeException(nameof(StaleMessageWindow),
                    $"stale-message window must be at least the recovery's tick of {FeedOptionDefaults.RecoveryTick}, was {value}");
            _staleMessageWindow = AtMost(value, FeedOptionDefaults.MaxStaleMessageDuration, "stale-message window",
                nameof(StaleMessageWindow));
        }
    }

    /// <summary>
    /// The exchange the feed's queues are bound to. Default "oddinfeed"; not blank and at most 255 bytes in UTF-8.
    /// </summary>
    public string ExchangeName
    {
        get => _exchangeName;
        init => _exchangeName = Exchange(value, "exchange name", nameof(ExchangeName));
    }

    /// <summary>
    /// The exchange a replay session's queue is bound to. Default "oddinreplay"; not blank and at most 255 bytes in
    /// UTF-8.
    /// </summary>
    public string ReplayExchangeName
    {
        get => _replayExchangeName;
        init => _replayExchangeName = Exchange(value, "replay exchange name", nameof(ReplayExchangeName));
    }

    /// <summary>
    /// Logs the calls to the API. Default false. A line can be missing when the client's logger cannot
    /// keep up; the loss is reported in the log.
    /// </summary>
    public bool ApiCallLogging
    {
        get => _apiCallLogging;
        init => _apiCallLogging = value;
    }

    /// <summary>
    /// How long a catalog may serve a value stale before it is degraded. Default 1 h; positive and at most a day.
    /// </summary>
    public TimeSpan CatalogStaleLimit
    {
        get => _catalogStaleLimit;
        init => _catalogStaleLimit = PositiveAtMost(value, FeedOptionDefaults.MaxHealthLimit, "catalog stale limit",
            nameof(CatalogStaleLimit));
    }

    /// <summary>
    /// How long a callback may run before the watch counts it stalled. Default null, which means the larger of 30 s
    /// and 2 x the HTTP timeout + 5 s; when set, positive and at most a day.
    /// </summary>
    public TimeSpan? CallbackStallLimit
    {
        get => _callbackStallLimit;
        init
        {
            if (value is { } limit)
                PositiveAtMost(limit, FeedOptionDefaults.MaxHealthLimit, "callback stall limit", nameof(CallbackStallLimit));
            _callbackStallLimit = value;
        }
    }

    /// <summary>
    /// How long a thread's queue may stand still before the watch counts it stalled. Default null, which means the
    /// larger of 30 s and 2 x the HTTP timeout + 5 s; when set, positive and at most a day.
    /// </summary>
    public TimeSpan? QueueStallLimit
    {
        get => _queueStallLimit;
        init
        {
            if (value is { } limit)
                PositiveAtMost(limit, FeedOptionDefaults.MaxHealthLimit, "queue stall limit", nameof(QueueStallLimit));
            _queueStallLimit = value;
        }
    }

    /// <summary>How often the feed's watch over its own threads looks. Default 5 s; a second to a minute.</summary>
    public TimeSpan WatchdogInterval
    {
        get => _watchdogInterval;
        init
        {
            if (value < FeedOptionDefaults.MinWatchdogInterval || value > FeedOptionDefaults.MaxWatchdogInterval)
                throw new ArgumentOutOfRangeException(nameof(WatchdogInterval),
                    $"watchdog interval must be {FeedOptionDefaults.MinWatchdogInterval} to {FeedOptionDefaults.MaxWatchdogInterval}, was {value}");
            _watchdogInterval = value;
        }
    }

    /// <summary>
    /// How long the broker connection may be down before it is degraded. Default 60 s; positive and at most a day.
    /// </summary>
    public TimeSpan ConnectionDownLimit
    {
        get => _connectionDownLimit;
        init => _connectionDownLimit = PositiveAtMost(value, FeedOptionDefaults.MaxHealthLimit,
            "connection down limit", nameof(ConnectionDownLimit));
    }

    /// <summary>
    /// The locales whose catalogs are loaded in the background, each once, in order. Default none; each must name a
    /// language and not be null.
    /// </summary>
    public IReadOnlyList<CultureInfo> PreloadLocales
    {
        get => _preloadLocales;
        init => _preloadLocales = CopyPreloadLocales(value, nameof(PreloadLocales));
    }

    /// <summary>
    /// The certificates that replace the system's store when the broker's certificate is checked. Default null, which
    /// means the system's store. The list replaces the system's store and does not add to it; the host name is checked
    /// in any case, and revocation is not checked. The certificates are copied without their private keys, from their
    /// raw data. An empty list or one with a null entry is refused.
    /// </summary>
    public IReadOnlyList<X509Certificate2>? MessagingTrustedCertificates
    {
        get => _messagingTrustedCertificates;
        init => _messagingTrustedCertificates = CopyTrustedCertificates(value, nameof(MessagingTrustedCertificates));
    }

    /// <summary>The raw data of <see cref="MessagingTrustedCertificates"/>, which equality and the adapter use.</summary>
    internal IReadOnlyList<byte[]>? MessagingTrustedCertificateData =>
        _messagingTrustedCertificates is TrustedCertificatesList list ? list.RawData : null;

    /// <summary>
    /// Whether the match each feed message names is loaded in the background as the message arrives. Default false.
    /// </summary>
    public bool EagerEntityPreload
    {
        get => _eagerEntityPreload;
        init => _eagerEntityPreload = value;
    }

    /// <summary>
    /// How far ahead of its producer's real time a live message's timestamp may be. Default 30 s; positive and at
    /// most a day.
    /// </summary>
    public TimeSpan FutureStampMargin
    {
        get => _futureStampMargin;
        init => _futureStampMargin = PositiveAtMost(value, FeedOptionDefaults.MaxFutureStampMargin,
            "future stamp margin", nameof(FutureStampMargin));
    }

    /// <summary>
    /// How old a live message may be to replace a status of a later timestamp. Default null, which means the smaller
    /// of 10 s and half of <see cref="FutureStampMargin"/>; when set, positive and at most half of
    /// <see cref="FutureStampMargin"/>.
    /// </summary>
    public TimeSpan? TimelyMessageAge
    {
        get => _timelyMessageAge;
        init
        {
            if (value is { } age)
                Positive(age, "timely message age", nameof(TimelyMessageAge));
            _timelyMessageAge = value;
        }
    }

    private static TimeSpan Positive(TimeSpan duration, string what, string paramName)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(paramName, $"{what} must be positive, was {duration}");
        return duration;
    }

    private static TimeSpan AtMost(TimeSpan duration, TimeSpan max, string what, string paramName)
    {
        if (duration > max)
            throw new ArgumentOutOfRangeException(paramName, $"{what} must be at most {max}, was {duration}");
        return duration;
    }

    private static TimeSpan PositiveAtMost(TimeSpan duration, TimeSpan max, string what, string paramName) =>
        AtMost(Positive(duration, what, paramName), max, what, paramName);

    private static string Exchange(string? name, string what, string paramName)
    {
        if (name is null)
            throw new ArgumentNullException(paramName, $"{what} must not be null");
        if (string.IsNullOrWhiteSpace(name) || Encoding.UTF8.GetByteCount(name) > FeedOptionDefaults.MaxExchangeNameBytes)
            throw new ArgumentException(
                $"{what} must not be blank, nor longer than {FeedOptionDefaults.MaxExchangeNameBytes} bytes in UTF-8, was \"{name}\"",
                paramName);
        return name;
    }

    private static PreloadLocalesList CopyPreloadLocales(IReadOnlyList<CultureInfo>? locales, string paramName)
    {
        if (locales is null)
            throw new ArgumentNullException(paramName, "preload locales must not be null");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copy = new List<CultureInfo>();
        foreach (var locale in locales)
        {
            if (locale is null)
                throw new ArgumentNullException(paramName, "preload locales must not contain null");
            if (string.IsNullOrEmpty(locale.Name))
                throw new ArgumentException($"preload locales must name a language, was \"{locale.Name}\"", paramName);
            if (seen.Add(locale.Name))
                copy.Add(locale);
        }

        return new PreloadLocalesList(copy);
    }

    private static TrustedCertificatesList? CopyTrustedCertificates(
        IReadOnlyList<X509Certificate2>? certificates,
        string paramName)
    {
        if (certificates is null)
            return null;
        if (certificates.Count == 0)
            throw new ArgumentException("messaging trusted certificates must not be empty", paramName);
        if (certificates is TrustedCertificatesList existing)
        {
            IReadOnlyList<byte[]> existingRaw = existing.RawData;
            var existingCopies = existingRaw.Select(raw => X509CertificateLoader.LoadCertificate(raw)).ToList();
            return new TrustedCertificatesList(existingCopies, existingRaw);
        }

        var copies = new List<X509Certificate2>(certificates.Count);
        var rawData = new List<byte[]>(certificates.Count);
        foreach (X509Certificate2 certificate in certificates)
        {
            if (certificate is null)
                throw new ArgumentNullException(paramName, "messaging trusted certificates must not contain null");
            byte[] raw = certificate.RawData;
            rawData.Add(raw);
            copies.Add(X509CertificateLoader.LoadCertificate(raw));
        }

        return new TrustedCertificatesList(copies, rawData);
    }

    private sealed class TrustedCertificatesList : ReadOnlyCollection<X509Certificate2>
    {
        private readonly byte[][] _rawData;

        internal TrustedCertificatesList(IList<X509Certificate2> items, IEnumerable<byte[]> rawData)
            : base(items)
        {
            _rawData = [.. rawData];
        }

        internal IReadOnlyList<byte[]> RawData => _rawData;

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(this, obj))
                return true;
            if (obj is not TrustedCertificatesList other || Count != other.Count)
                return false;
            for (var i = 0; i < Count; i++)
            {
                if (!_rawData[i].AsSpan().SequenceEqual(other._rawData[i]))
                    return false;
            }

            return true;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (byte[] raw in _rawData)
                hash.AddBytes(raw);
            return hash.ToHashCode();
        }
    }

    private sealed class PreloadLocalesList : ReadOnlyCollection<CultureInfo>
    {
        internal PreloadLocalesList(IList<CultureInfo> items)
            : base(items)
        {
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(this, obj))
                return true;
            if (obj is not PreloadLocalesList other || Count != other.Count)
                return false;
            for (var i = 0; i < Count; i++)
            {
                if (!string.Equals(this[i].Name, other[i].Name, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var locale in this)
                hash.Add(locale.Name, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }
}
