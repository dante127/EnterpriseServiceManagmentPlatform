using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ServiceManagement.ApiTests.Infrastructure;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;
using Xunit;

namespace ServiceManagement.ApiTests;

/// <summary>
/// A requester holds tickets.read so it can follow its own tickets - not so it can read
/// the organisation's. These tests pin that boundary through the real HTTP surface.
/// </summary>
public class TicketScopingApiTests : IClassFixture<DatabaseFixture>
{
    private readonly DatabaseFixture _fixture;

    public TicketScopingApiTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task A_requester_cannot_read_a_ticket_raised_by_somebody_else()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        Guid foreignTicketId;

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);

            // A ticket raised by the agent - i.e. not by the requester who will probe it.
            foreignTicketId = await context.Tickets
                .Select(ticket => ticket.Id)
                .FirstAsync();
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new(
            "Bearer",
            await LoginAsync(client, DatabaseSeeder.RequesterEmail, DatabaseSeeder.RequesterPassword));

        var response = await client.GetAsync($"/api/v1/tickets/{foreignTicketId}");

        // 404, not 403: answering "forbidden" would confirm the ticket exists.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [SkippableFact]
    public async Task A_requester_cannot_widen_their_search_with_a_requester_filter()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        Guid somebodyElse;

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);

            somebodyElse = await context.Users
                .Where(user => user.Email == DatabaseSeeder.AgentEmail)
                .Select(user => user.Id)
                .SingleAsync();
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new(
            "Bearer",
            await LoginAsync(client, DatabaseSeeder.RequesterEmail, DatabaseSeeder.RequesterPassword));

        // The query string asks for another user's tickets; it must be overridden by the
        // caller's own scope rather than honoured.
        var response = await client.GetAsync($"/api/v1/tickets?requesterId={somebodyElse}&pageSize=100");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var items = payload["data"]!["items"]!.AsArray();

        items.Should().NotBeEmpty();

        foreach (var item in items)
        {
            item!["requesterId"]!.GetValue<Guid>().Should().NotBe(somebodyElse);
        }
    }

    [SkippableFact]
    public async Task A_requester_cannot_raise_a_ticket_on_behalf_of_somebody_else()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        Guid agentId;
        Guid serviceId;
        Guid categoryId;

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);

            agentId = await context.Users
                .Where(user => user.Email == DatabaseSeeder.AgentEmail)
                .Select(user => user.Id)
                .SingleAsync();

            serviceId = await context.Services.Select(service => service.Id).FirstAsync();
            categoryId = await context.ServiceCategories.Select(category => category.Id).FirstAsync();
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new(
            "Bearer",
            await LoginAsync(client, DatabaseSeeder.RequesterEmail, DatabaseSeeder.RequesterPassword));

        var response = await client.PostAsJsonAsync("/api/v1/tickets", new
        {
            title = "Impersonation attempt",
            description = "Raised for somebody else.",
            serviceId,
            categoryId,
            requesterId = agentId
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [SkippableFact]
    public async Task An_agent_still_sees_every_ticket()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new(
            "Bearer",
            await LoginAsync(client, DatabaseSeeder.ManagerEmail, DatabaseSeeder.ManagerPassword));

        var response = await client.GetAsync("/api/v1/tickets?pageSize=100");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        payload["data"]!["totalCount"]!.GetValue<int>().Should().BeGreaterThan(0);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();

        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return payload["data"]!["accessToken"]!.GetValue<string>();
    }
}
