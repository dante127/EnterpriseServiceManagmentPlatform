using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Identity;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Infrastructure.BackgroundJobs;
using ServiceManagement.Infrastructure.Notifications;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;

namespace ServiceManagement.IntegrationTests;

/// <summary>
/// The outbox exists to make notification delivery survive process death, so the two
/// things worth proving are that a queued message really becomes an inbox row, and that
/// two dispatchers racing over the same batch do <b>not</b> double-deliver.
///
/// The second case is the one that only a real database can settle: it is the application
/// lock, not application-level coordination, that serialises the dispatchers.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class OutboxDispatcherTests
{
    private readonly DatabaseFixture _fixture;

    public OutboxDispatcherTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task A_queued_message_becomes_an_inbox_row_and_is_marked_processed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        var (userId, entityId) = await SeedAsync();

        await RunDispatcherAsync();
        await RunDispatcherAsync();

        await using var context = _fixture.CreateContext();

        var inbox = await context.Notifications.Where(row => row.UserId == userId).ToListAsync();
        inbox.Should().ContainSingle();
        inbox[0].Type.Should().Be(NotificationType.TicketAssigned);
        inbox[0].EntityId.Should().Be(entityId);

        var message = await context.NotificationOutbox.SingleAsync();
        message.ProcessedAt.Should().NotBeNull();
        message.Attempts.Should().Be(0);
    }

    [SkippableFact]
    public async Task Two_dispatchers_racing_the_same_batch_deliver_once()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        var (userId, _) = await SeedAsync();

        // Two independent workers, both told to drain the same backlog at the same time.
        await Task.WhenAll(RunDispatcherAsync(), RunDispatcherAsync());

        await using var context = _fixture.CreateContext();

        var delivered = await context.Notifications
            .Where(row => row.UserId == userId)
            .CountAsync();

        delivered.Should().Be(1, "the application lock serialises the dispatchers");
    }

    [SkippableFact]
    public async Task A_message_that_failed_too_often_is_parked()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();
        var (userId, _) = await SeedAsync();

        // Simulate a poisoned row: at the attempt ceiling it must not be picked up.
        await using (var context = _fixture.CreateContext())
        {
            var message = await context.NotificationOutbox.SingleAsync();

            for (var attempt = 0; attempt < OutboxNotificationDispatcher.MaxAttempts; attempt++)
            {
                message.RecordFailure("simulated delivery failure");
            }

            await context.SaveChangesAsync();
        }

        await RunDispatcherAsync();

        await using var verification = _fixture.CreateContext();

        var parked = await verification.NotificationOutbox.SingleAsync();
        parked.ProcessedAt.Should().BeNull();
        parked.Attempts.Should().Be(OutboxNotificationDispatcher.MaxAttempts);

        (await verification.Notifications.CountAsync()).Should().Be(0,
            "a parked message is surfaced for an operator, not silently retried forever");
    }

    private async Task<(Guid UserId, string EntityId)> SeedAsync()
    {
        await using var context = _fixture.CreateContext();

        await DatabaseSeeder.SeedAsync(
            context,
            new IdentityPasswordHasher(),
            DatabaseFixture.Clock);

        var userId = await context.Users
            .Where(user => user.Email == DatabaseSeeder.RequesterEmail)
            .Select(user => user.Id)
            .FirstAsync();

        var entityId = Guid.NewGuid().ToString();

        context.NotificationOutbox.Add(new NotificationOutboxMessage(
            userId,
            NotificationType.TicketAssigned,
            "Ticket assigned",
            "Ticket INC-1 was assigned to you.",
            DatabaseFixture.Clock.UtcNow,
            "Ticket",
            entityId));

        await context.SaveChangesAsync();

        return (userId, entityId);
    }

    /// <summary>Runs one dispatcher cycle against the container database.</summary>
    private async Task RunDispatcherAsync()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(_fixture.ConnectionString));
        services.AddScoped<IApplicationDbContext>(provider =>
            provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<INotificationService, OutboxNotificationService>();
        services.AddSingleton<IDateTimeProvider>(DatabaseFixture.Clock);

        var options = Options.Create(new BackgroundJobOptions());

        using var provider = services.BuildServiceProvider();

        var dispatcher = new OutboxNotificationDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<OutboxNotificationDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await dispatcher.StopAsync(CancellationToken.None);
    }
}
