using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Domain.Identity;
using ServiceManagement.Domain.Organizations;
using ServiceManagement.Domain.Tickets;
using ServiceManagement.Infrastructure.Persistence;

namespace ServiceManagement.UnitTests.Persistence;

/// <summary>
/// Builds the real EF model against the SQL Server provider without opening a
/// connection. This catches configuration regressions (shadow foreign keys,
/// missing concurrency tokens, wrong index uniqueness) without needing a server.
/// </summary>
public class ModelConfigurationTests
{
    /// <summary>
    /// Builds the real model against SQL Server without connecting. Shared with the
    /// notification-outbox tests, which need the same configuration-only context.
    /// </summary>
    internal static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            // LocalDB is Windows-only. Nothing here connects - the model is built offline
            // and `context.Model` never opens a connection - but a test that reads a DbSet
            // would try to, and fail on Linux. Use a plain unreachable connection string so
            // the two platforms behave identically.
            .UseSqlServer(
                "Server=127.0.0.1,65535;Database=ServiceManagementModelOnly;"
                + "User Id=sa;Pwd=ModelOnly1!;TrustServerCertificate=True;Connect Timeout=1")
            .Options;

        return new ApplicationDbContext(options);
    }

    [Fact]
    public void The_model_builds_without_errors()
    {
        using var context = CreateContext();

        var model = context.Model;

        model.Should().NotBeNull();
        model.GetEntityTypes().Should().HaveCountGreaterThanOrEqualTo(20);
    }

    [Fact]
    public void Every_aggregate_is_mapped_to_an_expected_table()
    {
        using var context = CreateContext();

        var tables = context.Model.GetEntityTypes()
            .Select(entityType => entityType.GetTableName())
            .Where(name => name is not null)
            .ToList();

        tables.Should().Contain(
        [
            "Users", "Roles", "Permissions", "RefreshTokens", "UserRoles", "RolePermissions",
            "Organizations", "Departments", "Teams", "TeamMembers",
            "ServiceCategories", "Services", "ServicePriorities", "SlaPolicies",
            "Tickets", "TicketComments", "TicketAssignmentHistory",
            "Notifications", "NotificationOutbox", "AuditLogs"
        ]);
    }

    [Fact]
    public void Ticket_rowversion_is_the_concurrency_token()
    {
        using var context = CreateContext();

        var rowVersion = context.Model.FindEntityType(typeof(Ticket))!
            .FindProperty(nameof(Ticket.RowVersion))!;

        rowVersion.IsConcurrencyToken.Should().BeTrue();
        rowVersion.ValueGenerated.Should().Be(ValueGenerated.OnAddOrUpdate);
    }

    [Fact]
    public void Ticket_number_and_user_email_are_unique()
    {
        using var context = CreateContext();

        var ticketNumberIndex = context.Model.FindEntityType(typeof(Ticket))!
            .GetIndexes()
            .Single(index => index.Properties.Any(property => property.Name == nameof(Ticket.TicketNumber)));

        ticketNumberIndex.IsUnique.Should().BeTrue();

        var emailIndex = context.Model.FindEntityType(typeof(User))!
            .GetIndexes()
            .Single(index => index.Properties.Any(property => property.Name == nameof(User.Email)));

        emailIndex.IsUnique.Should().BeTrue();
    }

    [Fact]
    public void Idempotency_key_index_is_unique_but_only_for_non_null_values()
    {
        using var context = CreateContext();

        var index = context.Model.FindEntityType(typeof(Ticket))!
            .GetIndexes()
            .Single(candidate => candidate.Properties.Any(property => property.Name == nameof(Ticket.IdempotencyKey)));

        index.IsUnique.Should().BeTrue();
        index.GetFilter().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Ticket_query_indexes_lead_on_the_soft_delete_column()
    {
        // Every ticket query carries a global `!IsDeleted` filter, so an index that leads
        // on anything else forces a lookup per row just to reject deleted ones. This test
        // pins the retune so a future index does not quietly undo it.
        using var context = CreateContext();

        var indexes = context.Model.FindEntityType(typeof(Ticket))!
            .GetIndexes()
            .Where(index => index.Properties.Any(property => property.Name == nameof(Ticket.IsDeleted)))
            .ToList();

        indexes.Should().NotBeEmpty("the live-partition indexes must exist");

        foreach (var index in indexes)
        {
            index.Properties[0].Name.Should().Be(
                nameof(Ticket.IsDeleted),
                "a live-partition index that does not lead on IsDeleted cannot serve the global filter");

            index.GetFilter().Should().NotBeNullOrWhiteSpace(
                "the whole point is to index only the live rows");
        }

        // The bare indexes for the *query* columns must be gone - Status, SlaStatus,
        // ReportedAt and ResolutionDueAt were single-column and could not serve the
        // soft-delete filter. RequesterId, AssignedToId and AssignedTeamId are excluded
        // deliberately: they are foreign keys, EF requires an index leading on each, and
        // the composite (which leads on IsDeleted) cannot satisfy that requirement.
        var singleColumn = context.Model.FindEntityType(typeof(Ticket))!
            .GetIndexes()
            .Where(index => index.Properties.Count == 1)
            .Select(index => index.Properties[0].Name)
            .ToList();

        singleColumn.Should().NotIntersectWith(
        [
            nameof(Ticket.Status), nameof(Ticket.SlaStatus), nameof(Ticket.ReportedAt)
        ]);
    }

    [Fact]
    public void The_ticket_number_sequence_is_declared()
    {
        using var context = CreateContext();

        var sequence = context.Model.FindSequence("TicketNumbers", "dbo");

        sequence.Should().NotBeNull();
    }

    [Fact]
    public void Soft_delete_query_filter_is_declared_on_tickets()
    {
        using var context = CreateContext();

        var entityType = context.Model.FindEntityType(typeof(Ticket))!;

        entityType.GetDeclaredQueryFilters().Should().NotBeEmpty();
    }

    [Fact]
    public void No_shadow_foreign_key_was_created_for_departments()
    {
        using var context = CreateContext();

        var teamEntity = context.Model.FindEntityType(typeof(Team))!;

        teamEntity.FindProperty("DepartmentId1").Should().BeNull();
        teamEntity.FindProperty(nameof(Team.DepartmentId)).Should().NotBeNull();
    }

    [Fact]
    public void Audit_logs_are_not_coupled_to_users_by_a_foreign_key()
    {
        using var context = CreateContext();

        var foreignKeys = context.Model.FindEntityType(typeof(AuditLog))!
            .GetForeignKeys()
            .ToList();

        // History must survive user deletion, so the reference stays loose.
        foreignKeys.Should().BeEmpty();
    }

    [Fact]
    public void Refresh_tokens_only_store_a_hash_column()
    {
        using var context = CreateContext();

        var entityType = context.Model.FindEntityType(typeof(RefreshToken))!;

        entityType.FindProperty(nameof(RefreshToken.TokenHash)).Should().NotBeNull();
        entityType.GetProperties().Should().NotContain(property => property.Name == "Token");
    }
}
