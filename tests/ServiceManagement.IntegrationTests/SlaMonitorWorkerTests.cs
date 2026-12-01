using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Domain.Sla;
using ServiceManagement.Infrastructure.BackgroundJobs;
using ServiceManagement.Infrastructure.Notifications;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.IntegrationTests.Infrastructure;

namespace ServiceManagement.IntegrationTests;

/// <summary>
/// Drives a real <see cref="SlaMonitorWorker"/> cycle against SQL Server.
///
/// The worker's whole job is a side effect - recompute SLA state, then emit exactly one
/// notification per recipient per transition - and none of that can be asserted without a
/// database. This closes the "SLA monitor cycle is untested" gap in the review.
///
/// Note what is and is not real here: the worker, its scope factory, the DbContext, the
/// job lock and the outbox service are real. Only the clock is fixed, so "is this ticket
/// now breached" is decided by the test rather than by wall-clock time.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SlaMonitorWorkerTests
{
    private readonly DatabaseFixture _fixture;

    public SlaMonitorWorkerTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task A_breached_ticket_is_promoted_and_queues_one_notification_per_recipient()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        var now = DatabaseFixture.Clock.UtcNow;
        var (ticketId, requesterId, assigneeId) = await CreateOpenTicketAsync(now);

        // Move "now" past the resolution target: the ticket must breach.
        var afterDue = now.AddMinutes(300);

        await RunCycleAsync(afterDue);

        await using var context = _fixture.CreateContext();

        var ticket = await context.Tickets.SingleAsync(candidate => candidate.Id == ticketId);
        ticket.SlaStatus.Should().Be(SlaStatus.Breached);

        var queued = await context.NotificationOutbox
            .Where(message => message.EntityId == ticketId.ToString())
            .ToListAsync();

        // Requester and assignee, exactly once each - not once per cycle.
        queued.Should().HaveCount(2);
        queued.Select(message => message.UserId).Should().BeEquivalentTo([requesterId, assigneeId]);
        queued.Should().OnlyContain(message => message.Type == NotificationType.SlaBreached);
        queued.Should().OnlyContain(message => message.ProcessedAt == null);
    }

    [SkippableFact]
    public async Task A_second_cycle_does_not_queue_the_same_notification_again()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        var now = DatabaseFixture.Clock.UtcNow;
        var (ticketId, _, _) = await CreateOpenTicketAsync(now);

        var afterDue = now.AddMinutes(300);

        await RunCycleAsync(afterDue);
        await RunCycleAsync(afterDue);

        await using var context = _fixture.CreateContext();

        var queued = await context.NotificationOutbox
            .Where(message => message.EntityId == ticketId.ToString())
            .CountAsync();

        // Idempotency: the second tick sees no state change and must stay silent.
        queued.Should().Be(2);
    }

    [SkippableFact]
    public async Task A_ticket_still_inside_its_window_is_left_alone()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        var now = DatabaseFixture.Clock.UtcNow;
        var (ticketId, _, _) = await CreateOpenTicketAsync(now);

        // Well inside the 30-minute first-response target.
        await RunCycleAsync(now.AddMinutes(2));

        await using var context = _fixture.CreateContext();

        var ticket = await context.Tickets.SingleAsync(candidate => candidate.Id == ticketId);
        ticket.SlaStatus.Should().Be(SlaStatus.WithinSla);

        // Scoped to this ticket. A global count of zero assumed the database held nothing
        // else, but every test now starts from the seeded baseline, and the seeded tickets
        // legitimately cross their SLA windows as the clock advances - so the monitor's
        // notifications for them are correct behaviour, not a failure. What this test is
        // about is the ticket it created.
        var forThisTicket = await context.NotificationOutbox
            .CountAsync(message => message.EntityId == ticketId.ToString());

        forThisTicket.Should().Be(0);
    }

    [SkippableFact]
    public async Task An_at_risk_ticket_is_promoted_before_it_breaches()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        var now = DatabaseFixture.Clock.UtcNow;
        var (ticketId, _, _) = await CreateOpenTicketAsync(now);

        // AtRiskThresholdPercent is "the portion of the window after which the state
        // becomes AtRisk": 20 means the last 20%, so a 30-minute first-response window
        // turns at-risk at 24 minutes (80% elapsed) and breaches at 30. 27 minutes is
        // inside that band - 6 would still be WithinSla and the assertion would fail.
        await RunCycleAsync(now.AddMinutes(27));

        await using var context = _fixture.CreateContext();

        var ticket = await context.Tickets.SingleAsync(candidate => candidate.Id == ticketId);
        ticket.SlaStatus.Should().Be(SlaStatus.AtRisk);

        var queued = await context.NotificationOutbox
            .Where(message => message.EntityId == ticketId.ToString())
            .ToListAsync();

        queued.Should().NotBeEmpty();
        queued.Should().OnlyContain(message => message.Type == NotificationType.SlaNearBreach);
    }

    /// <summary>
    /// Creates an assigned, in-SLA ticket whose first-response target is 30 minutes out,
    /// and returns the ids the assertions need.
    /// </summary>
    private async Task<(Guid TicketId, Guid RequesterId, Guid AssigneeId)> CreateOpenTicketAsync(
        DateTimeOffset reportedAt)
    {
        await using var context = _fixture.CreateContext();

        var requesterId = await context.Users
            .Where(user => user.Email == DatabaseSeeder.RequesterEmail)
            .Select(user => user.Id)
            .FirstAsync();

        var assigneeId = await context.Users
            .Where(user => user.Email == DatabaseSeeder.AgentEmail)
            .Select(user => user.Id)
            .FirstAsync();

        var service = await context.Services
            .Include(candidate => candidate.Category)
            .FirstAsync();

        var priority = await context.ServicePriorities
            .OrderBy(candidate => candidate.Level)
            .FirstAsync();

        var ticket = new Domain.Tickets.Ticket(
            $"TKT-SLA-{Guid.NewGuid():N}"[..20],
            "Printer is offline",
            "Created by the SLA monitor worker test.",
            service.Id,
            service.CategoryId,
            priority.Id,
            requesterId,
            reportedAt);

        ticket.ApplySlaPolicy(30, 240, 20);
        ticket.AssignToUser(assigneeId, requesterId, "SLA worker test", reportedAt.AddMinutes(1));

        context.Tickets.Add(ticket);
        await context.SaveChangesAsync();

        return (ticket.Id, requesterId, assigneeId);
    }

    /// <summary>Runs exactly one worker cycle with a pinned clock.</summary>
    private async Task RunCycleAsync(DateTimeOffset now)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(_fixture.ConnectionString));
        services.AddScoped<IApplicationDbContext>(provider =>
            provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<INotificationService, OutboxNotificationService>();

        services.AddSingleton<IDateTimeProvider>(new FixedClock(now));
        services.AddSingleton(Options.Create(new BackgroundJobOptions()));
        services.AddSingleton(Options.Create(new SlaOptions()));
        services.AddSingleton(Options.Create(new NotificationsOptions()));

        await using var provider = services.BuildServiceProvider();

        var worker = new SlaMonitorWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new BackgroundJobOptions()),
            NullLogger<SlaMonitorWorker>.Instance);

        // StartAsync runs the first cycle immediately; StopAsync ends the timer loop.
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
    }

    private sealed class FixedClock : IDateTimeProvider
    {
        public FixedClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }
}
