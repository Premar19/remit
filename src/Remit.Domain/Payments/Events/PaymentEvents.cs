using Remit.Domain.Common;

namespace Remit.Domain.Payments.Events;

/// <summary>
/// Raised when a payment is accepted. This is the event the outbox carries and the
/// ledger consumer acts on.
///
/// Events carry primitives rather than domain objects: they are serialised to JSON
/// and read by a separate process, possibly after a deployment that changed the
/// domain types.
/// </summary>
public sealed record PaymentRequested(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PaymentId,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string CurrencyCode,
    string IdempotencyKey) : IDomainEvent;

/// <summary>Raised once ledger entries have been posted for a payment.</summary>
public sealed record PaymentSettled(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PaymentId) : IDomainEvent;

/// <summary>Raised when a payment is rejected before any entries were posted.</summary>
public sealed record PaymentFailed(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PaymentId,
    string Reason) : IDomainEvent;

/// <summary>
/// Raised when a settled payment must be undone. The compensation consumer posts
/// reversing entries in response.
/// </summary>
public sealed record PaymentReversed(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PaymentId,
    string Reason) : IDomainEvent;
