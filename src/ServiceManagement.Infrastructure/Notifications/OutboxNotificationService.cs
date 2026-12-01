using Microsoft.Extensions.Logging;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Domain.Notifications;

namespace ServiceManagement.Infrastructure.Notifications;

/// <summary>
/// Writes notifications to the outbox instead of directly to the notification table.
///
/// The outbox row is staged on the same <c>DbContext</c> the business change used, so the
/// next <c>SaveChangesAsync</c> commits both atomically - a crash between "ticket
/// assigned" and "notification stored" can no longer drop the notification.
/// <see cref="BackgroundJobs.OutboxNotificationDispatcher"/> drains the queue into the
/// per-user inbox.
///
/// This type deliberately does <b>not</b> call <c>SaveChangesAsync</c> itself: committing
/// is the caller's responsibility, and that is what ties the two writes together.
/// </summary>
public sealed class OutboxNotificationService : INotificationService
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IDateTimeProvider _clock;
    private readonly ILogger<OutboxNotificationService> _logger;

    public OutboxNotificationService(
        IApplicationDbContext dbContext,
        IDateTimeProvider clock,
        ILogger<OutboxNotificationService> logger)
    {
        _dbContext = dbContext;
        _clock = clock;
        _logger = logger;
    }

    public Task NotifyAsync(NotificationMessage message, CancellationToken cancellationToken = default)
        => NotifyManyAsync([message], cancellationToken);

    public Task NotifyManyAsync(
        IEnumerable<NotificationMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var batch = messages.ToList();

        if (batch.Count == 0)
        {
            return Task.CompletedTask;
        }

        var now = _clock.UtcNow;

        foreach (var message in batch)
        {
            _dbContext.NotificationOutbox.Add(new NotificationOutboxMessage(
                message.UserId,
                message.Type,
                message.Title,
                message.Message,
                now,
                message.EntityName,
                message.EntityId,
                message.CorrelationId));
        }

        _logger.LogInformation(
            "Queued {NotificationCount} notification(s) of type(s) {NotificationTypes} in the outbox.",
            batch.Count,
            string.Join(",", batch.Select(message => message.Type).Distinct()));

        // No SaveChangesAsync: the caller's unit of work commits this with the change that
        // caused it. See the class remarks.
        return Task.CompletedTask;
    }
}
