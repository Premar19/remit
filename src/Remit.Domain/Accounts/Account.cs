using Remit.Domain.Common;
using Remit.Domain.ValueObjects;

namespace Remit.Domain.Accounts;

/// <summary>
/// An account that ledger entries are posted against.
///
/// Note what is deliberately absent: there is no Balance column. A balance is the
/// sum of this account's ledger entries, so the ledger is the single source of
/// truth and a stored total can never drift away from it.
/// </summary>
public sealed class Account
{
    // EF Core materialises through this; the null-forgiving assignments are safe
    // because EF populates every property immediately after construction.
    private Account()
    {
        Name = null!;
        Currency = null!;
    }

    private Account(Guid id, string name, Currency currency, bool allowsOverdraft)
    {
        Id = id;
        Name = name;
        Currency = currency;
        AllowsOverdraft = allowsOverdraft;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; }

    /// <summary>Every entry posted to this account must be in this currency.</summary>
    public Currency Currency { get; private set; }

    /// <summary>
    /// Bumped by SQL Server on every UPDATE to this row, and used as the optimistic
    /// concurrency token.
    ///
    /// This column only does its job if a transaction actually writes to the account
    /// row. Because balances are derived from LedgerEntry rows, inserting entries
    /// alone would leave Account untouched, EF would never put RowVersion in the
    /// WHERE clause, and two concurrent payments could both pass the same funds check
    /// and overdraw the account. <see cref="LastLedgerEntryAt"/> exists to close that
    /// gap: posting entries updates it, which forces the concurrency check to fire.
    /// </summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>
    /// When an entry was last posted against this account. Its real purpose is to
    /// guarantee the account row is written whenever the ledger changes.
    /// </summary>
    public DateTimeOffset? LastLedgerEntryAt { get; private set; }

    /// <summary>
    /// Whether this account may be overdrawn.
    ///
    /// Customer accounts cannot be. A funding account can: money entering the system
    /// has to come from somewhere, and in double-entry terms that source is a
    /// liability that runs negative. Without such an account the very first payment
    /// would be impossible, because every account would start empty and no entry
    /// could ever be posted.
    /// </summary>
    public bool AllowsOverdraft { get; private set; }

    public static Account Open(string name, Currency currency, bool allowsOverdraft = false)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidValueException("Account name is required.");
        }

        return new Account(Guid.CreateVersion7(), name.Trim(), currency, allowsOverdraft);
    }

    /// <summary>
    /// Marks the account row dirty so the optimistic concurrency token is checked.
    /// Called by the ledger whenever entries are posted; never call it directly.
    /// </summary>
    internal void RecordLedgerActivity(DateTimeOffset occurredAt) => LastLedgerEntryAt = occurredAt;
}
