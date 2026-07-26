using Remit.Domain.Accounts;
using Remit.Domain.Payments;

namespace Remit.Application.Abstractions;

/// <summary>
/// The persistence contracts the use cases depend on.
///
/// These are declared here, in the layer that consumes them, and implemented in
/// Infrastructure. That inversion is what lets Application be tested without a
/// database and keeps EF Core out of the use cases entirely.
/// </summary>
public interface IAccountRepository
{
    /// <summary>Loads an account for writing. The returned instance is tracked, so
    /// changes the domain makes to it are persisted by the unit of work.</summary>
    Task<Account?> FindAsync(Guid id, CancellationToken cancellationToken);

    void Add(Account account);

    Task<IReadOnlyList<Account>> ListAsync(CancellationToken cancellationToken);
}

public interface IPaymentRepository
{
    /// <summary>Read-only lookup used to detect a replayed request.</summary>
    Task<Payment?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    Task<Payment?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Loads a payment for modification. The returned instance is tracked, so a status
    /// change and the domain events it raises are persisted by the unit of work.
    /// </summary>
    Task<Payment?> FindTrackedAsync(Guid id, CancellationToken cancellationToken);

    void Add(Payment payment);
}

/// <summary>
/// Commits everything staged in the current unit of work as one transaction.
///
/// The domain events raised along the way become outbox rows inside that same
/// transaction, which is what makes "the payment exists" and "the world will be
/// told about it" a single atomic fact.
/// </summary>
public interface IUnitOfWork
{
    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>Thrown when a referenced account does not exist. Maps to 404.</summary>
public sealed class AccountNotFoundException(Guid accountId)
    : Exception($"Account {accountId} was not found.")
{
    public Guid AccountId { get; } = accountId;
}

/// <summary>
/// Thrown when a write violated a unique index.
///
/// Infrastructure translates the provider-specific error into this so the use cases
/// can react to a lost race without referencing SQL Server error numbers.
/// </summary>
public sealed class DuplicateKeyException(string message, Exception innerException)
    : Exception(message, innerException);

/// <summary>
/// Thrown when an optimistic concurrency token did not match, meaning another
/// transaction modified the row after this one read it.
/// </summary>
public sealed class ConcurrencyConflictException(string message, Exception innerException)
    : Exception(message, innerException);
