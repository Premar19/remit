namespace Remit.Domain.Payments;

/// <summary>
/// Explicit numeric values because these are persisted; reordering the members
/// must never silently reinterpret existing rows.
/// </summary>
public enum PaymentStatus
{
    /// <summary>Accepted and durably recorded, but no money has moved yet.</summary>
    Pending = 0,

    /// <summary>Ledger entries have been posted.</summary>
    Settled = 1,

    /// <summary>Rejected before any entries were posted.</summary>
    Failed = 2,

    /// <summary>Settled, then undone by compensating entries. The originals remain.</summary>
    Reversed = 3,
}
