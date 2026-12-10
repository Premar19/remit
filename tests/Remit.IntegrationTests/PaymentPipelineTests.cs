using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Remit.Api;
using Remit.Domain.Payments;
using Remit.Infrastructure.Messaging;
using Remit.Infrastructure.Persistence;
using Remit.IntegrationTests.Infrastructure;

namespace Remit.IntegrationTests;

/// <summary>
/// The four proofs, each run end to end against a real SQL Server and a real RabbitMQ.
/// Every one of them fails if its mechanism is removed, which is what makes them worth
/// having rather than merely green.
/// </summary>
[Collection(RemitIntegrationCollection.Name)]
public sealed class PaymentPipelineTests(RemitIntegrationContainers fixture)
{
    private readonly RemitIntegrationContainers _fixture = fixture;
    private readonly HttpClient _client = fixture.Api.CreateClient();

    /// <summary>
    /// The outbox exists so that a payment accepted while the pipeline is offline is
    /// still delivered, exactly once, when the pipeline returns. Here 50 payments are
    /// accepted with no workers running, then the workers start and must settle all 50
    /// with no loss and no duplication.
    /// </summary>
    [Fact]
    public async Task Payments_accepted_while_the_pipeline_is_offline_all_settle_exactly_once()
    {
        var run = NewRun();
        var destination = await CreateAccountAsync($"p1-dst-{run}");
        var source = await CreateAccountAsync($"p1-src-{run}", allowsOverdraft: true);
        var keyPrefix = $"p1-{run}-";

        // No workers running: the API records payments but nothing processes them.
        for (var i = 1; i <= 50; i++)
        {
            var (status, _) = await PostPaymentAsync($"{keyPrefix}{i}", source, destination, 10m);
            Assert.Equal(HttpStatusCode.Accepted, status);
        }

        await using (var db = _fixture.NewDbContext())
        {
            Assert.Equal(50, await db.Payments.CountAsync(p =>
                p.IdempotencyKey.StartsWith(keyPrefix) && p.Status == PaymentStatus.Pending));
            Assert.Equal(0, await db.LedgerEntries.CountAsync(e => e.AccountId == destination));
        }

        using var workers = _fixture.BuildWorkers();
        await workers.StartAsync();

        await WaitForAsync(
            async db => await db.Payments.CountAsync(p =>
                p.IdempotencyKey.StartsWith(keyPrefix) && p.Status == PaymentStatus.Settled) == 50,
            TimeSpan.FromSeconds(120));

        await workers.StopAsync();

        await using (var db = _fixture.NewDbContext())
        {
            Assert.Equal(50, await db.Payments.CountAsync(p =>
                p.IdempotencyKey.StartsWith(keyPrefix) && p.Status == PaymentStatus.Settled));

            // Exactly one credit reached the destination per payment: nothing lost,
            // nothing delivered twice.
            Assert.Equal(50, await db.LedgerEntries.CountAsync(e => e.AccountId == destination));

            // Every one of those events was published and marked processed.
            Assert.Equal(0, await db.OutboxMessages.CountAsync(m =>
                m.ProcessedAt == null && m.Payload.Contains(destination.ToString())));
        }
    }

    /// <summary>
    /// At-least-once delivery means the same message can arrive many times. The
    /// ProcessedMessage claim must collapse that to one effect. Here one event is
    /// published 50 times concurrently and must leave exactly one ledger pair.
    /// </summary>
    [Fact]
    public async Task Fifty_duplicate_deliveries_leave_exactly_one_ledger_effect()
    {
        var run = NewRun();
        var destination = await CreateAccountAsync($"p2-dst-{run}");
        var source = await CreateAccountAsync($"p2-src-{run}", allowsOverdraft: true);

        var (_, paymentId) = await PostPaymentAsync($"p2-{run}", source, destination, 25m);

        // Capture the queued event before anything consumes it.
        OutboxMessage message;
        await using (var db = _fixture.NewDbContext())
        {
            message = await db.OutboxMessages.AsNoTracking().FirstAsync(m =>
                m.Type == "PaymentRequested" && m.Payload.Contains(paymentId.ToString()));
        }

        using var workers = _fixture.BuildWorkers();
        await workers.StartAsync();

        // Publish the same message 50 times at once, on top of the relay's own single
        // delivery — a broker redelivering as aggressively as it ever might.
        var publisher = workers.Services.GetRequiredService<IMessagePublisher>();
        await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => publisher.PublishAsync(message, CancellationToken.None)));

        await WaitForAsync(async db =>
            await db.Payments.CountAsync(p => p.Id == paymentId && p.Status == PaymentStatus.Settled) == 1);

        // Let any remaining duplicates be delivered and rejected before asserting.
        await Task.Delay(TimeSpan.FromSeconds(2));
        await workers.StopAsync();

        await using (var db = _fixture.NewDbContext())
        {
            Assert.Equal(2, await db.LedgerEntries.CountAsync(e => e.PaymentId == paymentId));
            Assert.Equal(1, await db.ProcessedMessages.CountAsync(p =>
                p.MessageId == message.Id && p.ConsumerName == "LedgerConsumer"));
        }
    }

    /// <summary>
    /// Twenty payments race for a balance that covers ten. Optimistic concurrency must
    /// let exactly ten settle and no account overdraw, with the ledger still balanced.
    /// </summary>
    [Fact]
    public async Task Twenty_concurrent_payments_against_a_balance_for_ten_settle_exactly_ten()
    {
        var run = NewRun();
        var treasury = await CreateAccountAsync($"p3-tre-{run}", allowsOverdraft: true);
        var source = await CreateAccountAsync($"p3-src-{run}");
        var destination = await CreateAccountAsync($"p3-dst-{run}");

        using var workers = _fixture.BuildWorkers();
        await workers.StartAsync();

        // Fund the source with exactly enough for ten of the twenty payments.
        var (_, fundingId) = await PostPaymentAsync($"p3-fund-{run}", treasury, source, 1000m);
        await WaitForAsync(async db =>
            await db.Payments.CountAsync(p => p.Id == fundingId && p.Status == PaymentStatus.Settled) == 1);

        var keyPrefix = $"p3-{run}-";
        await Task.WhenAll(Enumerable.Range(1, 20)
            .Select(i => PostPaymentAsync($"{keyPrefix}{i}", source, destination, 100m)));

        await WaitForAsync(
            async db => await db.Payments.CountAsync(p =>
                p.IdempotencyKey.StartsWith(keyPrefix) && p.Status != PaymentStatus.Pending) == 20,
            TimeSpan.FromSeconds(120));

        await workers.StopAsync();

        await using var assertDb = _fixture.NewDbContext();

        Assert.Equal(10, await assertDb.Payments.CountAsync(p =>
            p.IdempotencyKey.StartsWith(keyPrefix) && p.Status == PaymentStatus.Settled));
        Assert.Equal(10, await assertDb.Payments.CountAsync(p =>
            p.IdempotencyKey.StartsWith(keyPrefix) && p.Status == PaymentStatus.Failed));

        // The source spent exactly its funded balance; not a penny of overdraft.
        Assert.Equal(0m, await assertDb.LedgerEntries
            .Where(e => e.AccountId == source)
            .SumAsync(e => e.Amount));
    }

    /// <summary>
    /// Reversing a settled payment must post compensating entries and restore the
    /// balances while leaving the originals in place, so the audit trail is intact.
    /// </summary>
    [Fact]
    public async Task Reversing_a_settled_payment_restores_balances_without_deleting_entries()
    {
        var run = NewRun();
        var source = await CreateAccountAsync($"p4-src-{run}", allowsOverdraft: true);
        var destination = await CreateAccountAsync($"p4-dst-{run}");

        using var workers = _fixture.BuildWorkers();
        await workers.StartAsync();

        var (_, paymentId) = await PostPaymentAsync($"p4-{run}", source, destination, 300m);
        await WaitForAsync(async db =>
            await db.Payments.CountAsync(p => p.Id == paymentId && p.Status == PaymentStatus.Settled) == 1);

        var reverse = await _client.PostAsJsonAsync(
            $"/payments/{paymentId}/reverse",
            new { reason = "integration-test reversal" });
        Assert.Equal(HttpStatusCode.Accepted, reverse.StatusCode);

        await WaitForAsync(async db =>
            await db.LedgerEntries.CountAsync(e =>
                e.PaymentId == paymentId && e.ReversalOfEntryId != null) == 2);

        await workers.StopAsync();

        await using var assertDb = _fixture.NewDbContext();
        var entries = await assertDb.LedgerEntries
            .Where(e => e.PaymentId == paymentId)
            .ToListAsync();

        // Two originals plus two reversals: the originals were never deleted.
        Assert.Equal(4, entries.Count);
        Assert.Equal(2, entries.Count(e => e.ReversalOfEntryId == null));
        Assert.Equal(2, entries.Count(e => e.ReversalOfEntryId != null));

        // The destination is back to where it started.
        Assert.Equal(0m, await assertDb.LedgerEntries
            .Where(e => e.AccountId == destination)
            .SumAsync(e => e.Amount));
    }

    private static string NewRun() => Guid.NewGuid().ToString("N")[..8];

    private async Task<Guid> CreateAccountAsync(string name, bool allowsOverdraft = false)
    {
        var response = await _client.PostAsJsonAsync(
            "/accounts",
            new { name, currency = "GBP", allowsOverdraft });

        response.EnsureSuccessStatusCode();

        var account = await response.Content.ReadFromJsonAsync<AccountResponse>();
        return account!.Id;
    }

    private async Task<(HttpStatusCode Status, Guid Id)> PostPaymentAsync(
        string idempotencyKey,
        Guid source,
        Guid destination,
        decimal amount)
    {
        var response = await _client.PostAsJsonAsync(
            "/payments",
            new
            {
                idempotencyKey,
                sourceAccountId = source,
                destinationAccountId = destination,
                amount,
                currency = "GBP",
            });

        var body = await response.Content.ReadFromJsonAsync<PaymentAcceptedResponse>();
        return (response.StatusCode, body!.Id);
    }

    private async Task WaitForAsync(Func<RemitDbContext, Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));

        while (DateTime.UtcNow < deadline)
        {
            await using (var db = _fixture.NewDbContext())
            {
                if (await condition(db))
                {
                    return;
                }
            }

            await Task.Delay(200);
        }

        throw new TimeoutException("The expected database state was not reached in time.");
    }
}
