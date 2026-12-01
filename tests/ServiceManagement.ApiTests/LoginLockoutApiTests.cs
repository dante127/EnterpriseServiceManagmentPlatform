using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ServiceManagement.ApiTests.Infrastructure;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;
using Xunit;

namespace ServiceManagement.ApiTests;

/// <summary>
/// Repeated failures against one account must lock it, not just consume an IP budget.
/// The lockout is configurable, so the factory drives it down to keep the test short.
/// </summary>
public class LoginLockoutApiTests : IClassFixture<DatabaseFixture>
{
    private readonly DatabaseFixture _fixture;

    public LoginLockoutApiTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Repeated_failures_lock_the_account_and_are_audited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        await using (var seedContext = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(seedContext, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory
        {
            DatabaseConnectionString = _fixture.ConnectionString,
            MaxFailedLoginAttempts = 3,
            LockoutMinutes = 15
        };

        using var client = factory.CreateClient();

        // Three wrong passwords reach the threshold.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var failed = await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = DatabaseSeeder.AgentEmail,
                password = "definitely-not-the-password"
            });

            failed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // The fourth attempt is blocked even though the password is now correct.
        var blocked = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = DatabaseSeeder.AgentEmail,
            password = DatabaseSeeder.AgentPassword
        });

        blocked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A locked account answers exactly like a wrong password, so it cannot be used to
        // discover which accounts exist.
        var body = JsonNode.Parse(await blocked.Content.ReadAsStringAsync())!;
        body["success"]!.GetValue<bool>().Should().BeFalse();
        body["message"]!.GetValue<string>().Should().NotContain("lock");

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var agent = await context.Users.SingleAsync(user => user.Email == DatabaseSeeder.AgentEmail);
        agent.FailedLoginCount.Should().BeGreaterThanOrEqualTo(3);
        agent.LockoutEndsAt.Should().NotBeNull();

        var lockoutAudited = await context.AuditLogs
            .AnyAsync(entry => entry.Action == AuditActions.AccountLockedOut && entry.UserId == agent.Id);

        lockoutAudited.Should().BeTrue();
    }

    [SkippableFact]
    public async Task A_successful_login_clears_earlier_failures()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        await using (var seedContext = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(seedContext, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory
        {
            DatabaseConnectionString = _fixture.ConnectionString,
            MaxFailedLoginAttempts = 5
        };

        using var client = factory.CreateClient();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = DatabaseSeeder.RequesterEmail,
                password = "wrong-password"
            });
        }

        var success = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = DatabaseSeeder.RequesterEmail,
            password = DatabaseSeeder.RequesterPassword
        });

        success.StatusCode.Should().Be(HttpStatusCode.OK);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var requester = await context.Users.SingleAsync(user => user.Email == DatabaseSeeder.RequesterEmail);
        requester.FailedLoginCount.Should().Be(0);
        requester.LockoutEndsAt.Should().BeNull();
    }
}
