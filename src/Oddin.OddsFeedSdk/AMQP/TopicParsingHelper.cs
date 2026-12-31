using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.AMQP;

/// <summary>Reads the parts of an AMQP message topic.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
    Justification = "The public names from 1.1.39.")]
public static class TopicParsingHelper
{
    /// <summary>The number of sections a topic has.</summary>
    public const int TOTAL_SECTIONS_COUNT = 8;

    /// <summary>The section that holds the event id.</summary>
    public const int EVENT_ID_SECTION_INDEX = 6;

    /// <summary>The section that holds the message type.</summary>
    public const int MESSAGE_TYPE_SECTION_INDEX = 3;

    /// <summary>The section that marks a live producer.</summary>
    public const int LIVE_SECTION_INDEX = 2;

    /// <summary>The section that marks a prematch producer.</summary>
    public const int PRE_SECTION_INDEX = 1;

    /// <summary>The section that holds the sport.</summary>
    public const int SPORT_SECTION_INDEX = 4;

    /// <summary>The producer string of a prematch producer.</summary>
    public const string PRE_PRODUCER_STRING = "pre";

    /// <summary>The producer string of a live producer.</summary>
    public const string LIVE_PRODUCER_STRING = "live";

    private const string SPORT_ID_PREFIX = "od:sport:";

    private static string[] GetSections(string topic)
    {
        var sections = topic.Split(".");
        if (sections.Length != TOTAL_SECTIONS_COUNT)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"AMQP message topic should consist of {TOTAL_SECTIONS_COUNT} sections. Only {sections.Length} were found!"));
        }

        return sections;
    }

    /// <summary>The type of the message in the topic, or <see cref="MessageType.UNKNOWN"/> when it is no name of a type. A number is taken as the value.</summary>
    public static MessageType GetMessageType(string topic)
    {
        var messageTypeString = GetSections(topic)[MESSAGE_TYPE_SECTION_INDEX];
        MessageType result;
        try
        {
            // Upper case independent of the machine's language: under a Turkish culture "fixture_change" would be "FİXTURE_CHANGE".
            result = Enum.Parse<MessageType>(messageTypeString.ToUpperInvariant());
        }
        catch (Exception e)
            when (e is ArgumentException
                  || e is ArgumentNullException
                  || e is OverflowException)
        {
            return MessageType.UNKNOWN;
        }

        return result;
    }

    /// <summary>The producer in the topic, or an empty string when it names neither prematch nor live.</summary>
    public static string GetProducer(string topic)
    {
        var sections = GetSections(topic);
        var isProducerLive = sections[LIVE_SECTION_INDEX] == LIVE_PRODUCER_STRING;
        var isProducerPre = sections[PRE_SECTION_INDEX] == PRE_PRODUCER_STRING;

        if (isProducerLive && isProducerPre == false)
            return LIVE_PRODUCER_STRING;

        if (isProducerPre && isProducerLive == false)
            return PRE_PRODUCER_STRING;

        return string.Empty;
    }

    /// <summary>The event id in the topic, or an empty string when the topic has none.</summary>
    public static string GetEventId(string topic)
    {
        var sections = GetSections(topic);
        // INFO: "-" in event ID section means ID is not specified
        return sections[EVENT_ID_SECTION_INDEX] == "-" ? string.Empty : sections[EVENT_ID_SECTION_INDEX];
    }

    /// <summary>The sport in the topic, or null when the topic is empty or has no sport.</summary>
    public static URN? GetSportURN(string? topic)
    {
        if (string.IsNullOrEmpty(topic))
        {
            return null;
        }

        var sections = GetSections(topic);
        // INFO: "-" in event ID section means ID is not specified
        return sections[SPORT_SECTION_INDEX] == "-" ? null : new URN(SPORT_ID_PREFIX + sections[SPORT_SECTION_INDEX]);
    }
}
