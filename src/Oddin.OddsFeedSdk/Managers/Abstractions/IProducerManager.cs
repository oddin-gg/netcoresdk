using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>The producers of the feed, as the client holds them.</summary>
public interface IProducerManager
{
    /// <summary>The producers of the producer list, in its order.</summary>
    IReadOnlyCollection<IProducer> Producers { get; }

    /// <summary>Disables the producer. Throws once the feed is opened.</summary>
    /// <param name="id">The id of the producer.</param>
    void DisableProducer(int id);

    /// <summary>The producer with this id, or an unknown producer when the list does not have it.</summary>
    /// <param name="id">The id of the producer.</param>
    /// <returns>The producer, never null.</returns>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "The public name from 1.1.39.")]
    IProducer Get(int id);

    /// <summary>
    /// The producer with this name, ignoring case, or an unknown producer when the list does not have
    /// it.
    /// </summary>
    /// <param name="name">The name of the producer; null matches nothing.</param>
    /// <returns>The producer, never null.</returns>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "The public name from 1.1.39.")]
    IProducer Get(string? name);

    /// <summary>Whether the producer list has a producer with this id.</summary>
    /// <param name="id">The id of the producer.</param>
    /// <returns>True when the list has it.</returns>
    bool Exists(int id);

    /// <summary>Whether the producer list has a producer with this name, ignoring case.</summary>
    /// <param name="name">The name of the producer; null matches nothing.</param>
    /// <returns>True when the list has it.</returns>
    bool Exists(string? name);

    /// <summary>
    /// Sets where recovery of the producer starts, as the time before a disconnect. Throws once the
    /// feed is opened; before that a time in the future or older than the producer's stateful recovery
    /// window is refused.
    /// </summary>
    /// <param name="id">The id of the producer.</param>
    /// <param name="timestamp">The time recovery starts at.</param>
    void AddTimestampBeforeDisconnect(int id, DateTime timestamp);

    /// <summary>Clears where recovery of the producer starts. Throws once the feed is opened.</summary>
    /// <param name="id">The id of the producer.</param>
    void RemoveTimestampBeforeDisconnect(int id);

    /// <summary>Opens the producers, so that no recovery start or disable lands after it.</summary>
    internal void Lock();
}
