namespace Remit.Infrastructure.Messaging;

/// <summary>
/// A message that failed repeatedly and has been set aside.
///
/// Without this, one permanently broken message is retried forever and blocks
/// everything queued behind it. Moving it here keeps the queue flowing and leaves
/// a durable record to inspect and replay once the cause is fixed.
/// </summary>
public sealed class DeadLetter
{
    private DeadLetter()
    {
        Type = null!;
        Payload = null!;
        Error = null!;
    }

    private DeadLetter(
        Guid messageId,
        string type,
        string payload,
        string error,
        int attempts,
        DateTimeOffset failedAt)
    {
        Id = Guid.CreateVersion7();
        MessageId = messageId;
        Type = type;
        Payload = payload;
        Error = error;
        Attempts = attempts;
        FailedAt = failedAt;
    }

    public Guid Id { get; private set; }

    /// <summary>The original message id, so a replay can be traced back to it.</summary>
    public Guid MessageId { get; private set; }

    public string Type { get; private set; }

    /// <summary>The original payload, kept intact so the message can be replayed unchanged.</summary>
    public string Payload { get; private set; }

    /// <summary>The failure that exhausted the retries.</summary>
    public string Error { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset FailedAt { get; private set; }

    /// <summary>Set when an operator replays the message from the admin dashboard.</summary>
    public DateTimeOffset? ReplayedAt { get; private set; }

    public bool IsReplayed => ReplayedAt is not null;

    public static DeadLetter Create(
        Guid messageId,
        string type,
        string payload,
        string error,
        int attempts,
        DateTimeOffset failedAt) => new(messageId, type, payload, error, attempts, failedAt);

    public void MarkReplayed(DateTimeOffset replayedAt) => ReplayedAt = replayedAt;
}
