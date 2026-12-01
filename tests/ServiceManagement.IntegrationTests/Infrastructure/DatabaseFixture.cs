using Microsoft.EntityFrameworkCore;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using Testcontainers.MsSql;

namespace ServiceManagement.IntegrationTests.Infrastructure;

/// <summary>
/// Spins up a disposable SQL Server container for the persistence tests.
///
/// The fixture is opt-in: containers are only started when
/// <c>ESMP_RUN_INTEGRATION_TESTS=1</c> is set and Docker is reachable, so the
/// suite stays green on a machine without a container runtime. Tests that need
/// the database call <c>Skip.IfNot(fixture.IsAvailable, ...)</c>.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    public const string EnvironmentVariableName = "ESMP_RUN_INTEGRATION_TESTS";

    private MsSqlContainer? _container;

    public string? ConnectionString { get; private set; }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(ConnectionString);

    public string UnavailableReason =>
        $"SQL Server container not available. Set {EnvironmentVariableName}=1 and start Docker to run this test.";

    public async Task InitializeAsync()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentVariableName),
                "1",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
                .Build();

            await _container.StartAsync();

            ConnectionString = _container.GetConnectionString();

            await using var context = CreateContext();
            await context.Database.MigrateAsync();
        }
        catch (Exception)
        {
            // Docker missing or the image could not be pulled: tests degrade to skipped.
            if (_container is not null)
            {
                await _container.DisposeAsync();
                _container = null;
            }

            ConnectionString = null;
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Creates a fresh context against the container database.</summary>
    public ApplicationDbContext CreateContext()
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException(UnavailableReason);
        }

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer(ConnectionString)
            .EnableSensitiveDataLogging()
            .Options;

        return new ApplicationDbContext(options);
    }

    /// <summary>
    /// Removes every seeded row so each test starts from a known state.
    ///
    /// This used to delete only the ticket-side tables, which left the seeded users in
    /// place. <c>DatabaseSeeder.SeedAsync</c> treats "any user exists" as "already
    /// bootstrapped" and returns immediately, so a test that reset after another test had
    /// run got the seeded users and no tickets: helpers that read the first ticket threw
    /// <c>InvalidOperationException: Sequence contains no elements</c>.
    ///
    /// The deletes run in one transaction, and that is not incidental. An earlier version
    /// ordered them wrongly and stopped halfway on a foreign-key error, leaving a database
    /// with no services but the seeded users still present - so the re-seed short-circuited
    /// and every later test failed on unrelated-looking data. All or nothing means a future
    /// ordering mistake fails one test loudly instead of poisoning the rest of the run.
    ///
    /// Order matters, children before parents, because these are real foreign keys:
    /// <c>Services.DefaultSlaPolicyId</c> references <c>SlaPolicies</c>, so services must
    /// be deleted before the policies they point at.
    /// </summary>
    public async Task ResetAsync()
    {
        await using var context = CreateContext();

        await using var transaction = await context.Database.BeginTransactionAsync();

        // Ticket-side data.
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.TicketAssignmentHistory");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.TicketComments");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Tickets");

        // Work queues and audit trail.
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Notifications");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.NotificationOutbox");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.AuditLogs");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.RefreshTokens");

        // Identity: memberships and grants before the rows they point at.
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.TeamMembers");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Teams");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.UserRoles");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Users");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.RolePermissions");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Roles");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Permissions");

        // Catalog and organisation. Services point at both a category and an SLA policy,
        // so they are deleted before either; departments point at the organisation.
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Services");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.SlaPolicies");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.ServiceCategories");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.ServicePriorities");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Departments");
        await context.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Organizations");

        await transaction.CommitAsync();

        // Re-seed immediately, so "reset and test" always starts from the documented baseline.
        //
        // Most tests called ResetAsync and then built on the seeded catalog and accounts
        // without seeding them, which worked only because the old reset left identity data
        // behind. Once the reset became a true reset those tests found an empty database.
        // Restoring the baseline here keeps every caller's starting state identical, and
        // makes the dependency explicit rather than accidental.
        await using var seedContext = CreateContext();

        await DatabaseSeeder.SeedAsync(
            seedContext,
            new IdentityPasswordHasher(),
            Clock);
    }

    public ApplicationDbContext CreateContextWithoutTracking()
    {
        var context = CreateContext();
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return context;
    }

    public static IDateTimeProvider Clock => new FixedClock(DateTimeOffset.Parse("2026-03-01T09:00:00+00:00"));

    private sealed class FixedClock : IDateTimeProvider
    {
        public FixedClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "database";
}
