using Microsoft.EntityFrameworkCore;
using Remit.Infrastructure.Messaging;
using Remit.Infrastructure.Persistence;

namespace Remit.Admin.Services;

/// <summary>
/// Puts a dead-lettered message back on the broker for another attempt.
///
/// The original event id is reused, so if the failure was transient the consumer
/// now succeeds, and if the message is genuinely poisonous it simply dead-letters
/// again rather than causing harm. The dead letter is marked replayed so the queue
/// shows what has already been retried.
/// </summary>
public sealed class ReplayService(
    IDbContextFactory<RemitDbContext> contextFactory,
    IMessagePublisher publisher,
    TimeProvider timeProvider)
{
    public async Task ReplayAsync(Guid deadLetterId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var deadLetter = await context.DeadLetters
            .FirstOrDefaultAsync(candidate => candidate.Id == deadLetterId, cancellationToken)
            .ConfigureAwait(false);

        if (deadLetter is null || deadLetter.IsReplayed)
        {
            return;
        }

        // Reconstruct the original message and republish it under the same id.
        var message = OutboxMessage.Create(
            deadLetter.MessageId,
            deadLetter.Type,
            deadLetter.Payload,
            timeProvider.GetUtcNow());

        await publisher.PublishAsync(message, cancellationToken).ConfigureAwait(false);

        deadLetter.MarkReplayed(timeProvider.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
