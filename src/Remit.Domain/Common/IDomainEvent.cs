namespace Remit.Domain.Common;

/// <summary>
/// Something that has already happened, stated in the past tense.
///
/// The domain raises these; it does not know how they travel. Infrastructure
/// serialises them into outbox rows inside the same transaction as the state
/// change, which is what makes "state changed" and "event recorded" atomic.
/// </summary>
public interface IDomainEvent
{
    /// <summary>Stable identity of this event, used by consumers to deduplicate.</summary>
    Guid EventId { get; }

    DateTimeOffset OccurredAt { get; }
}
