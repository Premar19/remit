using Microsoft.EntityFrameworkCore;
using Remit.Domain.Payments;
using Remit.Infrastructure.Persistence;

namespace Remit.Admin.Services;

public sealed record PaymentRow(
    Guid Id,
    string IdempotencyKey,
    decimal Amount,
    string Currency,
    PaymentStatus Status,
    string? FailureReason,
    DateTimeOffset UpdatedAt);

public sealed record DeadLetterRow(
    Guid Id,
    string Type,
    string Error,
    int Attempts,
    DateTimeOffset FailedAt,
    DateTimeOffset? ReplayedAt);

public sealed record AccountBalanceRow(string Name, string Currency, decimal Balance, bool AllowsOverdraft);

public sealed record CurrencyTotal(string Currency, decimal Total);

/// <summary>
/// Whether the ledger sums to zero in every currency. This is the system's headline
/// invariant, surfaced live: if it is ever false, money has appeared or vanished.
/// </summary>
public sealed record LedgerHealth(bool IsBalanced, IReadOnlyList<CurrencyTotal> Totals);

public sealed record DashboardSnapshot(
    IReadOnlyList<PaymentRow> RecentPayments,
    IReadOnlyDictionary<PaymentStatus, int> StatusCounts,
    IReadOnlyList<AccountBalanceRow> Balances,
    LedgerHealth Health,
    IReadOnlyList<DeadLetterRow> DeadLetters);

/// <summary>
/// Read-only queries for the dashboard.
///
/// A context factory rather than an injected context: the dashboard refreshes on a
/// timer, off the request thread, so each read takes its own short-lived context
/// instead of sharing one that is not safe to use concurrently.
/// </summary>
public sealed class DashboardQueries(IDbContextFactory<RemitDbContext> contextFactory)
{
    public async Task<DashboardSnapshot> LoadAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var recentPayments = await context.Payments
            .AsNoTracking()
            .OrderByDescending(payment => payment.UpdatedAt)
            .Take(12)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Status is stored as an int, so this groups in the database.
        var statusCounts = await context.Payments
            .AsNoTracking()
            .GroupBy(payment => payment.Status)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var accounts = await context.Accounts
            .AsNoTracking()
            .OrderBy(account => account.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Entries drive both the per-account balances and the zero-sum health check,
        // so they are loaded once and both are computed from them in memory.
        var entries = await context.LedgerEntries
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var deadLetters = await context.DeadLetters
            .AsNoTracking()
            .OrderByDescending(deadLetter => deadLetter.FailedAt)
            .Take(20)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var balances = accounts
            .Select(account => new AccountBalanceRow(
                account.Name,
                account.Currency.Code,
                entries.Where(entry => entry.AccountId == account.Id).Sum(entry => entry.Amount),
                account.AllowsOverdraft))
            .ToList();

        var totals = entries
            .GroupBy(entry => entry.Currency.Code)
            .Select(group => new CurrencyTotal(group.Key, group.Sum(entry => entry.Amount)))
            .OrderBy(total => total.Currency)
            .ToList();

        var health = new LedgerHealth(totals.All(total => total.Total == 0m), totals);

        return new DashboardSnapshot(
            recentPayments.Select(ToRow).ToList(),
            statusCounts.ToDictionary(item => item.Key, item => item.Count),
            balances,
            health,
            deadLetters.Select(ToRow).ToList());
    }

    private static PaymentRow ToRow(Payment payment) => new(
        payment.Id,
        payment.IdempotencyKey,
        payment.Amount,
        payment.Currency.Code,
        payment.Status,
        payment.FailureReason,
        payment.UpdatedAt);

    private static DeadLetterRow ToRow(Remit.Infrastructure.Messaging.DeadLetter deadLetter) => new(
        deadLetter.Id,
        deadLetter.Type,
        deadLetter.Error,
        deadLetter.Attempts,
        deadLetter.FailedAt,
        deadLetter.ReplayedAt);
}
