namespace Remit.Infrastructure.Messaging;

/// <summary>
/// An event waiting to be published, stored in the same database as the state
/// change that produced it.
///
/// This is the whole point of the outbox: the payment row and this row are written
/// by one transaction, so it is impossible to end up with a payment nobody was told
/// about, or an announcement of a payment that was rolled back.
/// </summary>
public sealed class OutboxMessage
{
    private OutboxMessage()
    {
        Type = null!;
        Payload = null!;
    }

    private OutboxMessage(Guid id, string type, string payload, DateTimeOffset occurredAt)
    {
        Id = id;
        Type = type;
        Payload = payload;
        OccurredAt = occurredAt;
    }

    /// <summary>
    /// Carried straight from the domain event's identifier, not generated here.
    ///
    /// The same value travels to the broker and is what consumers record in
    /// ProcessedMessage, so a message republished after a crash is recognised as
    /// the one already handled.
    /// </summary>
    public Guid Id { get; private set; }

    /// <summary>Contract name of the event, e.g. "PaymentRequested".</summary>
    public string Type { get; private set; }

    /// <summary>The event serialised as JSON.</summary>
    public string Payload { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>
    /// Null until the relay has published this message. The relay's query is
    /// "where ProcessedAt is null", so this column is the publish queue.
    /// </summary>
    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>How many publish attempts have been made. Drives backoff and dead-lettering.</summary>
    public int Attempts { get; private set; }

    /// <summary>The most recent publish failure, kept for diagnosis.</summary>
    public string? LastError { get; private set; }

    public bool IsPublished => ProcessedAt is not null;

    public static OutboxMessage Create(Guid eventId, string type, string payload, DateTimeOffset occurredAt) =>
        new(eventId, type, payload, occurredAt);

    /// <summary>
    /// Marks the message published.
    ///
    /// This necessarily happens after the broker has accepted the message, so a
    /// crash in between means the message is published again on restart. That is
    /// at-least-once delivery, and it is why consumers must be idempotent.
    /// </summary>
    public void MarkPublished(DateTimeOffset publishedAt)
    {
        ProcessedAt = publishedAt;
        LastError = null;
    }

    /// <summary>Records a failed publish attempt so the relay can back off and eventually dead-letter.</summary>
    public void RecordFailure(string error)
    {
        Attempts++;
        LastError = error;
    }
}
