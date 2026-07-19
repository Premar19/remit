namespace Remit.Domain.Common;

/// <summary>
/// Base for entities that record domain events as they change state.
///
/// Events accumulate in memory and are drained by the persistence layer at save
/// time. They are deliberately not dispatched here: dispatching before the
/// transaction commits would let a consumer observe a change that later rolls back.
/// </summary>
public abstract class Entity
{
    private readonly List<IDomainEvent> _domainEvents = [];

    /// <summary>Events raised since this entity was loaded or created.</summary>
    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    protected void Raise(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);

    /// <summary>Called by the persistence layer once events have been written to the outbox.</summary>
    public void ClearDomainEvents() => _domainEvents.Clear();
}
