using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Infrastructure.Persistence;

namespace ServiceManagement.Infrastructure.BackgroundJobs;

/// <summary>
/// Periodic housekeeping for the tables the platform grows without bound:
/// expired/revoked refresh tokens, old read notifications, delivered outbox messages and
/// expired audit records. Every operation is idempotent, bounded, and guarded by a
/// database application lock so replicas cannot double up.
///
/// Audit purging is the sensitive one: it is disabled unless configured, floored at
/// <see cref="RetentionOptions.MinimumAuditLogDays"/>, and logged at warning level with
/// the cutoff and row count so a purged audit trail is never silent.
/// </summary>
public sealed class MaintenanceWorker : BackgroundService
{
    internal const string JobName = "maintenance";

    private const int RetainedDaysAfterExpiry = 7;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BackgroundJobOptions _options;
    private readonly ILogger<MaintenanceWorker> _logger;

    public MaintenanceWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<BackgroundJobOptions> options,
        ILogger<MaintenanceWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Background processing is disabled by configuration; maintenance worker will not run.");
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(5, _options.RefreshTokenCleanupIntervalMinutes));
        _logger.LogInformation("Maintenance worker started. Running every {Interval}.", interval);

        // Run once at start-up, like the SLA monitor and the outbox dispatcher.
        //
        // Without this the first purge happens a full interval after boot, which for the
        // default of an hour means a freshly started service does no housekeeping for an
        // hour. It also made the worker untestable without waiting for a timer tick, and
        // the maintenance tests assert on a single start/stop cycle.
        // The first cycle is awaited by StartAsync (overridden below), so it has already
        // completed by the time this method runs.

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

            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Maintenance cycle failed and will be retried on the next tick.");
            }
        }
    }

    /// <summary>
    /// Runs one cycle before returning, so a fresh host purges once at boot instead of
    /// waiting a full interval, and a host that starts and stops promptly still does the work.
    /// <see cref="BackgroundService.StartAsync"/> otherwise returns as soon as
    /// <c>ExecuteAsync</c> yields, cancelling the first cycle mid-flight.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Enabled)
        {
            try
            {
                await RunAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A failing first cycle must not stop the host from starting; the timer retries.
                _logger.LogError(exception, "Maintenance cycle failed and will be retried on the next tick.");
            }
        }

        await base.StartAsync(cancellationToken);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var clock = services.GetRequiredService<IDateTimeProvider>();
        var notificationsOptions = services.GetRequiredService<IOptions<NotificationsOptions>>().Value;
        var retentionOptions = services.GetRequiredService<IOptions<RetentionOptions>>().Value;

        var ran = await DatabaseJobLock.RunExclusivelyAsync(
            dbContext,
            JobName,
            async token =>
            {
                var now = clock.UtcNow;
                var tokenCutoff = now.AddDays(-RetainedDaysAfterExpiry);

                var removedTokens = await dbContext.RefreshTokens
                    .Where(refreshToken =>
                        refreshToken.ExpiresAt < tokenCutoff
                        || (refreshToken.RevokedAt != null && refreshToken.RevokedAt < tokenCutoff))
                    .ExecuteDeleteAsync(token);

                var notificationCutoff = now.AddDays(
                    -Math.Max(1, notificationsOptions.ReadNotificationRetentionDays));

                var removedNotifications = await dbContext.Notifications
                    .Where(notification => notification.IsRead && notification.CreatedAt < notificationCutoff)
                    .ExecuteDeleteAsync(token);

                var removedOutbox = await PurgeDeliveredOutboxAsync(dbContext, now, retentionOptions, token);

                var removedAudit = await PurgeAuditLogsAsync(
                    dbContext,
                    now,
                    retentionOptions.EffectiveAuditLogDays,
                    token);

                _logger.LogInformation(
                    "Maintenance removed {RemovedTokens} expired refresh token(s), {RemovedNotifications} old "
                    + "notification(s), {RemovedOutbox} delivered outbox message(s) and {RemovedAudit} expired "
                    + "audit row(s).",
                    removedTokens,
                    removedNotifications,
                    removedOutbox,
                    removedAudit);
            },
            cancellationToken);

        if (!ran)
        {
            _logger.LogInformation("Another instance already holds the maintenance lock; skipping this tick.");
        }
    }

    /// <summary>
    /// Removes outbox rows that have already been turned into inbox notifications. They
    /// exist only as proof of delivery, so keeping them forever adds rows and index
    /// churn for nothing.
    /// </summary>
    private static async Task<int> PurgeDeliveredOutboxAsync(
        ApplicationDbContext dbContext,
        DateTimeOffset now,
        RetentionOptions options,
        CancellationToken cancellationToken)
    {
        if (options.ProcessedOutboxDays <= 0)
        {
            return 0;
        }

        var cutoff = now.AddDays(-options.ProcessedOutboxDays);

        return await dbContext.NotificationOutbox
            .Where(message => message.ProcessedAt != null && message.ProcessedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Removes audit rows older than the retention window.
    ///
    /// Two deliberate restrictions: <paramref name="retentionDays"/> of <c>0</c> disables
    /// the purge entirely, and the caller is expected to pass the floored value. The
    /// deletion is logged as a warning rather than at information level, because "the
    /// audit trail was shortened" is something an operator should see in the log stream
    /// without turning verbosity up.
    /// </summary>
    private async Task<int> PurgeAuditLogsAsync(
        ApplicationDbContext dbContext,
        DateTimeOffset now,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        var cutoff = now.AddDays(-retentionDays);

        var removed = await dbContext.AuditLogs
            .Where(auditLog => auditLog.OccurredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (removed > 0)
        {
            _logger.LogWarning(
                "Audit retention removed {RemovedAuditRows} audit row(s) older than {Cutoff:O} "
                + "({RetentionDays}-day window).",
                removed,
                cutoff,
                retentionDays);
        }

        return removed;
    }
}
