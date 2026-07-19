using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Remit.Domain.Accounts;
using Remit.Domain.Common;
using Remit.Domain.Ledgers;
using Remit.Domain.Payments;
using Remit.Domain.ValueObjects;
using Remit.Infrastructure.Messaging;

namespace Remit.Infrastructure.Persistence;

/// <summary>
/// The single database session. Business state and delivery state live in the same
/// database on purpose: that is the only reason a payment and its outbox message can
/// be written by one transaction.
/// </summary>
public sealed class RemitDbContext(DbContextOptions<RemitDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();

    public DbSet<DeadLetter> DeadLetters => Set<DeadLetter>();

    /// <summary>
    /// Converts every domain event raised during this unit of work into outbox rows,
    /// then saves everything at once.
    ///
    /// Because the outbox rows join the same <c>SaveChangesAsync</c> as the state
    /// change, EF wraps them in one transaction. Either the payment and its event
    /// are both committed or neither is. No caller has to remember to do this.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        DrainDomainEventsToOutbox();

        return await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private void DrainDomainEventsToOutbox()
    {
        var entities = ChangeTracker
            .Entries<Entity>()
            .Select(entry => entry.Entity)
            .Where(entity => entity.DomainEvents.Count > 0)
            .ToList();

        foreach (var entity in entities)
        {
            foreach (var domainEvent in entity.DomainEvents)
            {
                OutboxMessages.Add(OutboxMessage.Create(
                    domainEvent.EventId,
                    DomainEventContracts.NameOf(domainEvent),
                    DomainEventContracts.Serialize(domainEvent),
                    domainEvent.OccurredAt));
            }

            entity.ClearDomainEvents();
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // Currency is a domain type but a three-character string in the database.
        var currency = new ValueConverter<Currency, string>(
            value => value.Code,
            code => Currency.From(code));

        modelBuilder.Entity<Account>(account =>
        {
            account.ToTable("Accounts");
            account.HasKey(a => a.Id);
            account.Property(a => a.Name).HasMaxLength(200).IsRequired();
            account.Property(a => a.Currency).HasConversion(currency).HasMaxLength(3).IsRequired();

            // SQL Server bumps this on every UPDATE to the row. EF puts the value it
            // read into the WHERE clause, so a second writer that read the same value
            // updates zero rows and gets a concurrency exception instead of
            // overwriting the first writer's decision.
            account.Property(a => a.RowVersion).IsRowVersion();
        });

        modelBuilder.Entity<LedgerEntry>(entry =>
        {
            entry.ToTable("LedgerEntries");
            entry.HasKey(e => e.Id);
            entry.Property(e => e.Amount).HasPrecision(19, 4);
            entry.Property(e => e.Currency).HasConversion(currency).HasMaxLength(3).IsRequired();

            // Computed from other columns; nothing to store.
            entry.Ignore(e => e.Money);
            entry.Ignore(e => e.IsReversal);
            entry.Ignore(e => e.IsDebit);
            entry.Ignore(e => e.IsCredit);

            // Balances are derived by summing an account's entries, so this index is
            // on the hot path of every funds check.
            entry.HasIndex(e => e.AccountId);

            // Compensation needs to find everything posted for one payment.
            entry.HasIndex(e => e.PaymentId);

            // Restrict, not Cascade: deleting an account must never silently erase
            // the history of money that moved through it.
            entry.HasOne<Account>()
                .WithMany()
                .HasForeignKey(e => e.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Payment>(payment =>
        {
            payment.ToTable("Payments");
            payment.HasKey(p => p.Id);
            payment.Property(p => p.IdempotencyKey).HasMaxLength(200).IsRequired();

            // This unique index is the idempotency guarantee itself. Two concurrent
            // requests carrying the same key cannot both insert; the database rejects
            // the loser regardless of what the application code does.
            payment.HasIndex(p => p.IdempotencyKey).IsUnique();

            payment.Property(p => p.Amount).HasPrecision(19, 4);
            payment.Property(p => p.Currency).HasConversion(currency).HasMaxLength(3).IsRequired();
            payment.Property(p => p.Status).HasConversion<int>();
            payment.Property(p => p.FailureReason).HasMaxLength(1000);

            payment.Ignore(p => p.Money);
            payment.Ignore(p => p.IsTerminal);
            payment.Ignore(p => p.DomainEvents);

            payment.HasIndex(p => p.Status);
        });

        modelBuilder.Entity<OutboxMessage>(outbox =>
        {
            outbox.ToTable("OutboxMessages");

            // The key is the originating domain event's id, carried end to end.
            outbox.HasKey(m => m.Id);
            outbox.Property(m => m.Type).HasMaxLength(200).IsRequired();
            outbox.Property(m => m.Payload).IsRequired();
            outbox.Property(m => m.LastError).HasMaxLength(2000);
            outbox.Ignore(m => m.IsPublished);

            // A filtered index matching the relay's only query: unpublished messages,
            // oldest first. Published rows accumulate but stay out of the index.
            outbox.HasIndex(m => m.OccurredAt)
                .HasFilter("[ProcessedAt] IS NULL")
                .HasDatabaseName("IX_OutboxMessages_Unpublished");
        });

        modelBuilder.Entity<ProcessedMessage>(processed =>
        {
            processed.ToTable("ProcessedMessages");
            processed.Property(m => m.ConsumerName).HasMaxLength(200);

            // Composite key. Each consumer deduplicates independently, so one
            // consumer handling a message does not hide it from the others.
            processed.HasKey(m => new { m.MessageId, m.ConsumerName });
        });

        modelBuilder.Entity<DeadLetter>(deadLetter =>
        {
            deadLetter.ToTable("DeadLetters");
            deadLetter.HasKey(d => d.Id);
            deadLetter.Property(d => d.Type).HasMaxLength(200).IsRequired();
            deadLetter.Property(d => d.Payload).IsRequired();
            deadLetter.Property(d => d.Error).HasMaxLength(4000).IsRequired();
            deadLetter.Ignore(d => d.IsReplayed);
            deadLetter.HasIndex(d => d.MessageId);
        });

        base.OnModelCreating(modelBuilder);
    }
}
