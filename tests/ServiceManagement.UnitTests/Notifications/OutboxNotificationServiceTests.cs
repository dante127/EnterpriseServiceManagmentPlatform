using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Infrastructure.Notifications;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.UnitTests.Persistence;
using Xunit;

namespace ServiceManagement.UnitTests.Notifications;

/// <summary>
/// The outbox is only worth having if producing a notification does <b>not</b> commit on its
/// own. These tests pin that: <see cref="OutboxNotificationService"/> stages rows and leaves
/// the unit of work to the caller, so one <c>SaveChangesAsync</c> covers the business change
/// and its notifications together.
///
/// Everything here reads the changetracker, never a DbSet. The context is the real EF model
/// pointed at an unreachable server on purpose: staging is a local operation, and any test
/// that accidentally queries would fail loudly instead of needing a database.
/// </summary>
public class OutboxNotificationServiceTests
{
    [Fact]
    public async Task Producing_a_notification_stages_an_outbox_row_without_saving()
    {
        using var context = ModelConfigurationTests.CreateContext();
        var service = CreateService(context);

        await service.NotifyManyAsync(
        [
            new NotificationMessage(
                Guid.NewGuid(),
                NotificationType.TicketAssigned,
                "Ticket assigned",
                "Ticket INC-1 was assigned to you.",
                "Ticket",
                Guid.NewGuid().ToString())
        ]);

        // Staged, not persisted: the producing handler's SaveChanges commits it.
        context.ChangeTracker.Entries<NotificationOutboxMessage>()
            .Should().ContainSingle()
            .Which.State.Should().Be(Microsoft.EntityFrameworkCore.EntityState.Added);

        // The change tracker, not the DbSet: enumerating Notifications would execute a query
        // against a database this test deliberately never connects to.
        context.Notifications.Local.Should().BeEmpty();
    }

    [Fact]
    public async Task The_outbox_row_is_unprocessed_and_inherits_the_payload()
    {
        using var context = ModelConfigurationTests.CreateContext();
        var service = CreateService(context);

        var userId = Guid.NewGuid();
        var ticketId = Guid.NewGuid().ToString();

        await service.NotifyAsync(new NotificationMessage(
            userId,
            NotificationType.SlaBreached,
            "SLA breached",
            "Ticket INC-7 has breached its SLA target.",
            "Ticket",
            ticketId,
            "correlation-1"));

        var message = context.NotificationOutbox.Local.Single();

        message.UserId.Should().Be(userId);
        message.Type.Should().Be(NotificationType.SlaBreached);
        message.EntityId.Should().Be(ticketId);
        message.CorrelationId.Should().Be("correlation-1");
        message.IsProcessed.Should().BeFalse();
        message.Attempts.Should().Be(0);
        message.OccurredAt.Should().NotBe(default);
    }

    [Fact]
    public async Task An_empty_batch_stages_nothing()
    {
        using var context = ModelConfigurationTests.CreateContext();
        var service = CreateService(context);

        await service.NotifyManyAsync([]);

        context.ChangeTracker.Entries<NotificationOutboxMessage>().Should().BeEmpty();
    }

    [Fact]
    public void A_poisoned_message_is_recorded_rather_than_thrown()
    {
        var message = CreateMessage();

        message.RecordFailure(new string('x', 5000));

        message.Attempts.Should().Be(1);
        message.LastError.Should().HaveLength(1000);
    }

    private static NotificationOutboxMessage CreateMessage()
        => new(
            Guid.NewGuid(),
            NotificationType.TicketAssigned,
            "Ticket assigned",
            "Ticket INC-1 was assigned to you.",
            DateTimeOffset.UtcNow);

    private static OutboxNotificationService CreateService(ApplicationDbContext context)
        => new(
            context,
            new FixedClock(),
            NullLogger<OutboxNotificationService>.Instance);

    private sealed class FixedClock : IDateTimeProvider
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    }
}
