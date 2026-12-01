using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ServiceManagement.ApiTests.Infrastructure;
using ServiceManagement.Application.Common.Caching;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;
using Xunit;

namespace ServiceManagement.ApiTests;

/// <summary>
/// Proves that rotating a user's security stamp stops an already-issued access token
/// from working. Before the stamp check was wired into the JWT pipeline the token stayed
/// valid until it expired, so a deactivated account kept full access for up to half an
/// hour. Requires the SQL Server container, so the test is skipped without one.
/// </summary>
public class SecurityStampRevocationTests : IClassFixture<DatabaseFixture>
{
    private readonly DatabaseFixture _fixture;

    public SecurityStampRevocationTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task A_token_stops_working_once_the_account_is_deactivated()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        var token = await LoginAsync(client, DatabaseSeeder.AgentEmail, DatabaseSeeder.AgentPassword);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        // Sanity: the token works before the account changes.
        var before = await client.GetAsync("/api/v1/tickets");
        before.StatusCode.Should().Be(HttpStatusCode.OK);

        // Deactivate the account out of band, rotating its security stamp while the
        // already-issued access token is still unexpired.
        await using (var context = _fixture.CreateContext())
        {
            var agent = await context.Users.SingleAsync(user => user.Email == DatabaseSeeder.AgentEmail);
            agent.Deactivate();
            await context.SaveChangesAsync();
        }

        // The cached stamp entry has to be dropped for the test to see the change; the
        // API-side handlers do this themselves, this mimics that eviction.
        await EvictStampCacheAsync(factory, DatabaseSeeder.AgentEmail);

        var after = await client.GetAsync("/api/v1/tickets");

        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var body = await after.Content.ReadAsStringAsync();
        body.Should().Contain("\"success\":false");
    }

    [SkippableFact]
    public async Task A_token_stops_working_after_the_password_is_changed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        var token = await LoginAsync(client, DatabaseSeeder.AgentEmail, DatabaseSeeder.AgentPassword);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        await using (var context = _fixture.CreateContext())
        {
            var agent = await context.Users.SingleAsync(user => user.Email == DatabaseSeeder.AgentEmail);
            agent.SetPasswordHash(new IdentityPasswordHasher().Hash("Rotated#Password123!"));
            await context.SaveChangesAsync();
        }

        await EvictStampCacheAsync(factory, DatabaseSeeder.AgentEmail);

        var after = await client.GetAsync("/api/v1/tickets");

        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();

        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return payload["data"]!["accessToken"]!.GetValue<string>();
    }

    private static async Task EvictStampCacheAsync(ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var cache = scope.ServiceProvider.GetRequiredService<ICacheService>();

        var userId = await context.Users
            .Where(user => user.Email == email)
            .Select(user => user.Id)
            .SingleAsync();

        await cache.RemoveAsync(CacheKeys.SecurityStamp(userId));
    }
}
