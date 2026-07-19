using Remit.Domain.ValueObjects;

namespace Remit.Domain.Ledgers;

/// <summary>
/// One side of a double-entry posting. Immutable once written.
///
/// Entries are never updated or deleted. A mistake is corrected by posting an
/// opposing entry, which is what keeps the audit trail complete.
/// </summary>
public sealed class LedgerEntry
{
    private LedgerEntry() => Currency = null!; // EF Core

    internal LedgerEntry(
        Guid accountId,
        Guid paymentId,
        decimal amount,
        Currency currency,
        DateTimeOffset createdAt,
        Guid? reversalOfEntryId = null)
    {
        Id = Guid.CreateVersion7();
        AccountId = accountId;
        PaymentId = paymentId;
        Amount = amount;
        Currency = currency;
        CreatedAt = createdAt;
        ReversalOfEntryId = reversalOfEntryId;
    }

    public Guid Id { get; private set; }

    public Guid AccountId { get; private set; }

    /// <summary>The payment this entry was posted for. Reversals keep the original payment id.</summary>
    public Guid PaymentId { get; private set; }

    /// <summary>Signed: negative debits the account, positive credits it.</summary>
    public decimal Amount { get; private set; }

    public Currency Currency { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Set when this entry reverses another; null for original postings.</summary>
    public Guid? ReversalOfEntryId { get; private set; }

    public bool IsReversal => ReversalOfEntryId is not null;

    public bool IsDebit => Amount < 0m;

    public bool IsCredit => Amount > 0m;

    public Money Money => Money.Of(Amount, Currency);

    /// <summary>Produces the opposing entry that cancels this one out.</summary>
    internal LedgerEntry Reverse(DateTimeOffset occurredAt) =>
        new(AccountId, PaymentId, -Amount, Currency, occurredAt, Id);
}
