using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using ServiceManagement.Domain.Tickets;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;
using Xunit;

namespace ServiceManagement.IntegrationTests;

/// <summary>
/// Persistence behaviour that can only be proven against a real SQL Server:
/// schema compatibility, the rowversion concurrency contract and the ticket
/// number sequence. Tests are skipped when no container runtime is available.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class TicketPersistenceTests
{
    private readonly DatabaseFixture _fixture;

    public TicketPersistenceTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task A_ticket_round_trips_with_its_sla_deadlines()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();
        var scenario = await TestTicket.CreateAsync(_fixture, "TKT-900001");

        await using var context = _fixture.CreateContext();
        var persisted = await context.Tickets
            .Include(ticket => ticket.Comments)
            .SingleAsync(ticket => ticket.Id == scenario.TicketId);

        persisted.TicketNumber.Should().Be("TKT-900001");
        persisted.Status.Should().Be(TicketStatus.Assigned);
        persisted.FirstResponseDueAt.Should().Be(persisted.ReportedAt.AddMinutes(30));
        persisted.ResolutionDueAt.Should().Be(persisted.ReportedAt.AddMinutes(240));
        persisted.Comments.Should().ContainSingle();
        persisted.RowVersion.Should().NotBeEmpty();
    }

    [SkippableFact]
    public async Task Two_concurrent_updates_raise_a_concurrency_exception()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();
        var scenario = await TestTicket.CreateAsync(_fixture, "TKT-900002");

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        var firstCopy = await firstContext.Tickets.SingleAsync(ticket => ticket.Id == scenario.TicketId);
        var secondCopy = await secondContext.Tickets.SingleAsync(ticket => ticket.Id == scenario.TicketId);

        // The first writer wins.
        firstCopy.MarkFirstResponse(scenario.ReportedAt.AddMinutes(5));
        await firstContext.SaveChangesAsync();

        // The second writer still holds the stale rowversion, so SQL Server rejects it.
        secondCopy.UpdateDetails(
            secondCopy.Title,
            "Updated by the losing writer.",
            secondCopy.CategoryId,
            secondCopy.PriorityId);

        var act = async () => await secondContext.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [SkippableFact]
    public async Task The_ticket_number_sequence_hands_out_increasing_values()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await using var context = _fixture.CreateContext();

        // Enumerated without SingleAsync: SqlQueryRaw is composable, so SingleAsync wraps
        // the statement in a derived table, and SQL Server does not allow NEXT VALUE FOR
        // there. This is the same trap the ticket-number generator fell into.
        var first = await NextSequenceValueAsync(context);

        var second = await NextSequenceValueAsync(context);

        second.Should().BeGreaterThan(first);
    }

    private static async Task<long> NextSequenceValueAsync(ApplicationDbContext context)
    {
        var value = 0L;

        await foreach (var row in context.Database
            .SqlQueryRaw<long>("SELECT NEXT VALUE FOR dbo.TicketNumbers AS [Value]")
            .AsAsyncEnumerable())
        {
            value = row;
            break;
        }

        return value;
    }

    [SkippableFact]
    public async Task Soft_deleted_tickets_disappear_from_queries_but_stay_in_the_table()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();
        var scenario = await TestTicket.CreateAsync(_fixture, "TKT-900003");

        await using (var context = _fixture.CreateContext())
        {
            var ticket = await context.Tickets.SingleAsync(candidate => candidate.Id == scenario.TicketId);
            ticket.IsDeleted = true;
            ticket.DeletedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync();
        }

        await using (var context = _fixture.CreateContext())
        {
            var visible = await context.Tickets.AnyAsync(candidate => candidate.Id == scenario.TicketId);
            visible.Should().BeFalse();

            // The row itself is retained for auditing.
            var physical = await context.Tickets
                .IgnoreQueryFilters()
                .CountAsync(candidate => candidate.Id == scenario.TicketId);

            physical.Should().Be(1);
        }
    }

    [SkippableFact]
    public async Task A_duplicate_idempotency_key_is_rejected_by_the_unique_index()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();
        await TestTicket.CreateAsync(_fixture, "TKT-900004", idempotencyKey: "order-42");

        var act = async () => await TestTicket.CreateAsync(_fixture, "TKT-900005", idempotencyKey: "order-42");

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [SkippableFact]
    public async Task Editing_details_without_a_priority_change_keeps_the_ticket_inside_sla_monitoring()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();
        var scenario = await TestTicket.CreateAsync(_fixture, "TKT-900006");

        await using (var context = _fixture.CreateContext())
        {
            var ticket = await context.Tickets.SingleAsync(candidate => candidate.Id == scenario.TicketId);

            // A plain detail edit: the priority is echoed back unchanged, exactly as a UI
            // client that does not touch the priority field would send it.
            var priorityChanged = ticket.UpdateDetails(
                "Laptop will not boot (edited)",
                ticket.Description,
                ticket.CategoryId,
                ticket.PriorityId);

            priorityChanged.Should().BeFalse();
            await context.SaveChangesAsync();
        }

        await using (var context = _fixture.CreateContext())
        {
            var persisted = await context.Tickets.SingleAsync(candidate => candidate.Id == scenario.TicketId);

            // Previously both deadlines were nulled here and never restored, which also
            // removed the ticket from the SLA monitor's selection (it filters on
            // ResolutionDueAt != null).
            persisted.FirstResponseDueAt.Should().NotBeNull();
            persisted.ResolutionDueAt.Should().NotBeNull();

            var monitored = await context.Tickets
                .AnyAsync(candidate =>
                    candidate.Id == scenario.TicketId
                    && candidate.ResolutionDueAt != null
                    && candidate.SlaStatus != Domain.Sla.SlaStatus.Completed);

            monitored.Should().BeTrue();
        }
    }

    [SkippableFact]
    public async Task Seeding_twice_does_not_duplicate_reference_data()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        await using (var context = _fixture.CreateContext())
        {
            var userCount = await context.Users.CountAsync();
            var permissionCount = await context.Permissions.CountAsync();
            var ticketCount = await context.Tickets.CountAsync();

            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);

            (await context.Users.CountAsync()).Should().Be(userCount);
            (await context.Permissions.CountAsync()).Should().Be(permissionCount);
            (await context.Tickets.CountAsync()).Should().Be(ticketCount);
        }
    }

    /// <summary>Creates a realistic ticket through the real persistence path, using the seeded catalog.</summary>
    internal static class TestTicket
    {
        public static async Task<(Guid TicketId, DateTimeOffset ReportedAt)> CreateAsync(
            DatabaseFixture fixture,
            string ticketNumber,
            string? idempotencyKey = null)
        {
            await using var context = fixture.CreateContext();

            var requesterId = await context.Users
                .Where(user => user.Email == DatabaseSeeder.RequesterEmail)
                .Select(user => user.Id)
                .FirstAsync();

            var agentId = await context.Users
                .Where(user => user.Email == DatabaseSeeder.AgentEmail)
                .Select(user => user.Id)
                .FirstAsync();

            var service = await context.Services
                .Include(candidate => candidate.Category)
                .FirstAsync();

            var priority = await context.ServicePriorities
                .OrderBy(candidate => candidate.Level)
                .FirstAsync();

            var reportedAt = DatabaseFixture.Clock.UtcNow;

            var ticket = new Ticket(
                ticketNumber,
                "Laptop will not boot",
                "Integration scenario ticket created by the persistence test suite.",
                service.Id,
                service.CategoryId,
                priority.Id,
                requesterId,
                reportedAt);

            ticket.SetIdempotencyKey(idempotencyKey);
            ticket.ApplySlaPolicy(30, 240, 20);
            ticket.AssignToUser(agentId, requesterId, "Integration test assignment", reportedAt.AddMinutes(1));

            // A comment is part of the round-trip this fixture claims to exercise, and the
            // test asserts one survives. Nothing ever added it, so the assertion could not
            // pass. The graph is added as a whole below, so the comment is inserted with the
            // ticket rather than updated afterwards.
            ticket.AddComment(
                "Logged by the integration fixture.",
                requesterId,
                isInternal: false,
                reportedAt.AddMinutes(2));

            context.Tickets.Add(ticket);
            await context.SaveChangesAsync();

            return (ticket.Id, reportedAt);
        }
    }
}
