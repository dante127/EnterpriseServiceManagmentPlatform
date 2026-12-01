using ServiceManagement.Domain.Common;

namespace ServiceManagement.Domain.Notifications;

/// <summary>
/// A notification queued inside the same transaction as the change that caused it, so a
/// crash between "ticket assigned" and "notification written" cannot lose the
/// notification. <c>OutboxNotificationDispatcher</c> drains the queue afterwards.
///
/// The payload is stored as scalar columns rather than serialised JSON: the row is written
/// and read only by this platform, and columns keep the dispatcher's projection in SQL.
/// </summary>
public class NotificationOutboxMessage : BaseEntity
{
    private NotificationOutboxMessage()
    {
    }

    public NotificationOutboxMessage(
        Guid userId,
        NotificationType type,
        string title,
        string message,
        DateTimeOffset occurredAt,
        string? entityName = null,
        string? entityId = null,
        string? correlationId = null)
    {
        UserId = Guard.NotEmpty(userId, nameof(userId));
        Type = type;
        Title = Guard.NotBlank(title, nameof(title), 200);
        Message = Guard.NotBlank(message, nameof(message), 1000);
        OccurredAt = occurredAt;
        EntityName = entityName;
        EntityId = entityId;
        CorrelationId = correlationId;
    }

    public Guid UserId { get; private set; }

    public NotificationType Type { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string Message { get; private set; } = string.Empty;

    public string? EntityName { get; private set; }

    public string? EntityId { get; private set; }

    public string? CorrelationId { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>Set when the dispatcher has turned this message into a notification.</summary>
    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>Delivery attempts so far, so a poisoned message can be parked.</summary>
    public int Attempts { get; private set; }

    /// <summary>Last failure, kept for diagnosis.</summary>
    public string? LastError { get; private set; }

    public bool IsProcessed => ProcessedAt is not null;

    public void MarkProcessed(DateTimeOffset at) => ProcessedAt = at;

    public void RecordFailure(string error)
    {
        Attempts++;
        LastError = error.Length > 1000 ? error[..1000] : error;
    }
}
