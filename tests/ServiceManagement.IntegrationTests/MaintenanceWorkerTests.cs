using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Infrastructure.BackgroundJobs;
using ServiceManagement.Infrastructure.Notifications;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;

namespace ServiceManagement.IntegrationTests;

/// <summary>
/// Maintenance is the only component that deletes data on a schedule, so its behaviour is
/// pinned against a real database: what it removes, and - more importantly - what it
/// refuses to remove.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class MaintenanceWorkerTests
{
    private readonly DatabaseFixture _fixture;

    public MaintenanceWorkerTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Expired_audit_rows_are_purged_and_recent_ones_are_kept()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        await SeedAsync();

        var now = DatabaseFixture.Clock.UtcNow;

        await using (var context = _fixture.CreateContext())
        {
            context.AuditLogs.Add(CreateAudit("ancient", now.AddDays(-400)));
            context.AuditLogs.Add(CreateAudit("recent", now.AddDays(-10)));
            await context.SaveChangesAsync();
        }

        await RunMaintenanceAsync(now, new RetentionOptions { AuditLogDays = 365 });

        await using var verification = _fixture.CreateContext();

        var remaining = await verification.AuditLogs
            .Select(row => row.EntityId)
            .ToListAsync();

        remaining.Should().Contain("recent");
        remaining.Should().NotContain("ancient");
    }

    [SkippableFact]
    public async Task Audit_purging_is_off_when_configured_to_zero()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        await SeedAsync();

        var now = DatabaseFixture.Clock.UtcNow;

        await using (var context = _fixture.CreateContext())
        {
            context.AuditLogs.Add(CreateAudit("ancient", now.AddDays(-4000)));
            await context.SaveChangesAsync();
        }

        await RunMaintenanceAsync(now, new RetentionOptions { AuditLogDays = 0 });

        await using var verification = _fixture.CreateContext();

        (await verification.AuditLogs.CountAsync()).Should().Be(1,
            "0 means keep forever, not delete everything");
    }

    [SkippableFact]
    public async Task A_window_below_the_floor_cannot_delete_recent_history()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        await SeedAsync();

        var now = DatabaseFixture.Clock.UtcNow;

        await using (var context = _fixture.CreateContext())
        {
            // Two days old: a 1-day window would delete it, the 30-day floor must not.
            context.AuditLogs.Add(CreateAudit("two-days-old", now.AddDays(-2)));
            await context.SaveChangesAsync();
        }

        await RunMaintenanceAsync(now, new RetentionOptions { AuditLogDays = 1 });

        await using var verification = _fixture.CreateContext();

        (await verification.AuditLogs.CountAsync()).Should().Be(1,
            "the floor exists so a mistyped environment variable cannot wipe the audit trail");
    }

    [SkippableFact]
    public async Task Delivered_outbox_messages_are_purged_but_undelivered_ones_survive()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        var userId = await SeedAsync();

        var now = DatabaseFixture.Clock.UtcNow;

        await using (var context = _fixture.CreateContext())
        {
            var delivered = new NotificationOutboxMessage(
                userId,
                NotificationType.TicketAssigned,
                "Delivered",
                "Delivered a week ago.",
                now.AddDays(-20));
            delivered.MarkProcessed(now.AddDays(-20));

            var pending = new NotificationOutboxMessage(
                userId,
                NotificationType.TicketAssigned,
                "Pending",
                "Still pending.",
                now.AddDays(-20));

            context.NotificationOutbox.AddRange(delivered, pending);
            await context.SaveChangesAsync();
        }

        await RunMaintenanceAsync(now, new RetentionOptions { ProcessedOutboxDays = 7 });

        await using var verification = _fixture.CreateContext();

        var remaining = await verification.NotificationOutbox
            .Select(message => message.Title)
            .ToListAsync();

        remaining.Should().Contain("Pending", "an undelivered message must never be purged");
        remaining.Should().NotContain("Delivered");
    }

    private async Task<Guid> SeedAsync()
    {
        await using var context = _fixture.CreateContext();

        await DatabaseSeeder.SeedAsync(
            context,
            new IdentityPasswordHasher(),
            DatabaseFixture.Clock);

        return await context.Users
            .Where(user => user.Email == DatabaseSeeder.RequesterEmail)
            .Select(user => user.Id)
            .FirstAsync();
    }

    private static AuditLog CreateAudit(string entityId, DateTimeOffset occurredAt)
        => new(
            Guid.NewGuid(),
            "Test.Action",
            "Ticket",
            entityId,
            occurredAt,
            "127.0.0.1",
            Guid.NewGuid().ToString(),
            null,
            null);

    /// <summary>Runs exactly one maintenance cycle with a pinned clock and options.</summary>
    private async Task RunMaintenanceAsync(DateTimeOffset now, RetentionOptions retention)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(_fixture.ConnectionString));
        services.AddScoped<IApplicationDbContext>(provider =>
            provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<INotificationService, OutboxNotificationService>();

        services.AddSingleton<IDateTimeProvider>(new FixedClock(now));
        services.AddSingleton(Options.Create(new BackgroundJobOptions()));
        services.AddSingleton(Options.Create(new NotificationsOptions()));
        services.AddSingleton(Options.Create(retention));

        await using var provider = services.BuildServiceProvider();

        var worker = new MaintenanceWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new BackgroundJobOptions()),
            NullLogger<MaintenanceWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
    }

    private sealed class FixedClock : IDateTimeProvider
    {
        public FixedClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }
}
