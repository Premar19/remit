using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Remit.Application.Abstractions;
using Remit.Domain.Accounts;
using Remit.Domain.Payments;

namespace Remit.Infrastructure.Persistence;

internal sealed class AccountRepository(RemitDbContext context) : IAccountRepository
{
    /// <summary>
    /// Deliberately tracked. The ledger mutates the account row as part of posting
    /// entries, and that mutation is what arms the optimistic concurrency check.
    /// </summary>
    public Task<Account?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        context.Accounts.FirstOrDefaultAsync(account => account.Id == id, cancellationToken);

    public void Add(Account account) => context.Accounts.Add(account);

    public async Task<IReadOnlyList<Account>> ListAsync(CancellationToken cancellationToken) =>
        await context.Accounts
            .AsNoTracking()
            .OrderBy(account => account.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

internal sealed class PaymentRepository(RemitDbContext context) : IPaymentRepository
{
    // Read-only, so untracked: this is a lookup, never the start of a mutation.
    public Task<Payment?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        context.Payments
            .AsNoTracking()
            .FirstOrDefaultAsync(payment => payment.IdempotencyKey == idempotencyKey, cancellationToken);

    public Task<Payment?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        context.Payments
            .AsNoTracking()
            .FirstOrDefaultAsync(payment => payment.Id == id, cancellationToken);

    // Tracked, because the caller intends to change the payment's status.
    public Task<Payment?> FindTrackedAsync(Guid id, CancellationToken cancellationToken) =>
        context.Payments.FirstOrDefaultAsync(payment => payment.Id == id, cancellationToken);

    public void Add(Payment payment) => context.Payments.Add(payment);
}

/// <summary>
/// Commits the unit of work, translating provider-specific failures into the
/// intentions the Application layer declared.
///
/// Without this translation every caller wanting to handle a duplicate key would
/// need to know that SQL Server signals one with error 2601 or 2627, and the
/// database would have leaked upward through the whole codebase.
/// </summary>
internal sealed class UnitOfWork(RemitDbContext context) : IUnitOfWork
{
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            // Must be caught before DbUpdateException; it derives from it.
            throw new ConcurrencyConflictException(
                "A row was modified by another transaction after this one read it.", exception);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            throw new DuplicateKeyException("A unique constraint was violated.", exception);
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: UniqueIndexViolation or UniqueConstraintViolation };
}
