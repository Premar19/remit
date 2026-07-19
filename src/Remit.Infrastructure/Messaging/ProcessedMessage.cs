namespace Remit.Infrastructure.Messaging;

/// <summary>
/// A record that one consumer has handled one message. This is what makes
/// duplicate delivery harmless.
///
/// The primary key is (MessageId, ConsumerName), and that composite is doing real
/// work. Keyed on MessageId alone, the first consumer to handle a message would
/// block every other consumer from seeing it. Including the consumer name lets each
/// consumer deduplicate independently.
///
/// The row is inserted in the same transaction as the effect it guards, so
/// "the work happened" and "the work is recorded as done" commit together. A
/// duplicate arrives, the insert violates the primary key, and the consumer knows
/// to skip rather than double-post.
/// </summary>
public sealed class ProcessedMessage
{
    private ProcessedMessage() => ConsumerName = null!;

    private ProcessedMessage(Guid messageId, string consumerName, DateTimeOffset processedAt)
    {
        MessageId = messageId;
        ConsumerName = consumerName;
        ProcessedAt = processedAt;
    }

    /// <summary>The outbox message id, which is the originating domain event's id.</summary>
    public Guid MessageId { get; private set; }

    /// <summary>Which consumer handled it, e.g. "LedgerConsumer".</summary>
    public string ConsumerName { get; private set; }

    public DateTimeOffset ProcessedAt { get; private set; }

    public static ProcessedMessage Create(Guid messageId, string consumerName, DateTimeOffset processedAt) =>
        new(messageId, consumerName, processedAt);
}
