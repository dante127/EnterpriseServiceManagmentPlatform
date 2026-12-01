using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Infrastructure.Persistence;

namespace ServiceManagement.Infrastructure.BackgroundJobs;

/// <summary>
/// Drains <see cref="NotificationOutboxMessage"/> rows into real
/// <see cref="Notification"/> rows.
///
/// Producers write the outbox row in the same transaction as the change that caused it, so
/// a notification can no longer be lost when the process dies between the business commit
/// and the notification write. Delivery is at-least-once: a message stays pending until it
/// has been turned into notifications, and <c>Attempts</c> plus <c>LastError</c> make a
/// repeatedly failing message visible instead of silently retried forever.
///
/// The cycle is guarded by the same database application lock as the other workers, so
/// several replicas cannot double-deliver.
/// </summary>
public sealed class OutboxNotificationDispatcher : BackgroundService
{
    internal const string JobName = "notification-outbox";

    /// <summary>Messages parked after this many failures rather than retried forever.</summary>
    internal const int MaxAttempts = 10;

    private const int BatchSize = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BackgroundJobOptions _options;
    private readonly ILogger<OutboxNotificationDispatcher> _logger;

    public OutboxNotificationDispatcher(
        IServiceScopeFactory scopeFactory,
        IOptions<BackgroundJobOptions> options,
        ILogger<OutboxNotificationDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation(
                "Background processing is disabled by configuration; the notification outbox will not be drained.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.OutboxPollIntervalSeconds));

        _logger.LogInformation("Notification outbox dispatcher started. Polling every {Interval}.", interval);

        await RunSafelyAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            bool ticked;

            try
            {
                ticked = await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!ticked)
            {
                break;
            }

            await RunSafelyAsync(stoppingToken);
        }
    }

    /// <summary>
    /// Runs one cycle before returning, so work queued before start-up is delivered even if
    /// the host stops the worker promptly.
    ///
    /// <see cref="BackgroundService.StartAsync"/> returns as soon as <c>ExecuteAsync</c> first
    /// yields, and an immediate stop then cancels that first cycle part way through. The queue
    /// is left looking as though it was never drained.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Enabled)
        {
            await RunSafelyAsync(cancellationToken);
        }

        await base.StartAsync(cancellationToken);
    }

    private async Task RunSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Shutdown. Pending rows stay pending and are picked up after a restart.
        }
        catch (Exception exception)
        {
            // A failing batch must not kill the worker: pending rows are simply retried.
            _logger.LogError(
                exception,
                "Notification outbox dispatch failed and will be retried on the next tick.");
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var clock = services.GetRequiredService<IDateTimeProvider>();

        var ran = await DatabaseJobLock.RunExclusivelyAsync(
            dbContext,
            JobName,
            async token =>
            {
                var now = clock.UtcNow;

                var pending = await dbContext.NotificationOutbox
                    .Where(message => message.ProcessedAt == null && message.Attempts < MaxAttempts)
                    .OrderBy(message => message.OccurredAt)
                    .Take(BatchSize)
                    .ToListAsync(token);

                if (pending.Count == 0)
                {
                    return;
                }

                foreach (var message in pending)
                {
                    try
                    {
                        dbContext.Notifications.Add(new Notification(
                            message.UserId,
                            message.Type,
                            message.Title,
                            message.Message,
                            message.EntityName,
                            message.EntityId,
                            message.CorrelationId));

                        message.MarkProcessed(now);
                    }
                    catch (Exception exception)
                    {
                        // Validation on the aggregate rejected the payload: record it and
                        // move on so one poisoned message cannot block the queue.
                        message.RecordFailure(exception.Message);
                    }
                }

                await dbContext.SaveChangesAsync(token);

                _logger.LogInformation(
                    "Notification outbox dispatched {Delivered} of {Pending} pending message(s).",
                    pending.Count(message => message.IsProcessed),
                    pending.Count);
            },
            cancellationToken);

        if (!ran)
        {
            _logger.LogDebug("Another instance is draining the notification outbox; skipping this tick.");
        }
    }
}
