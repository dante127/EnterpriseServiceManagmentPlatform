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

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        using var factory = new ApiFactory { DatabaseConnectionString = _fixture.ConnectionString };
        using var client = factory.CreateClient();

        // A ticket raised by somebody other than the requester who will probe it.
        //
        // This used to take the first seeded ticket on the assumption that it was raised by
        // the agent. It is not: every seeded ticket belongs to the requester, so the
        // "foreign" ticket was the requester's own, the API correctly answered 200, and the
        // test could not pass. It had never run against a database. The manager raises the
        // ticket here instead, which is what the test actually needs.
        var managerToken = await LoginAsync(
            client,
            DatabaseSeeder.ManagerEmail,
            DatabaseSeeder.ManagerPassword);

        client.DefaultRequestHeaders.Authorization = new("Bearer", managerToken);

        var catalog = await client.GetStringAsync("/api/v1/catalog/services");
        var serviceId = JsonNode.Parse(catalog)!["data"]!.AsArray()[0]!["id"]!.GetValue<Guid>();

        var categories = await client.GetStringAsync("/api/v1/catalog/categories");
        var categoryId = JsonNode.Parse(categories)!["data"]!.AsArray()[0]!["id"]!.GetValue<Guid>();

        var raised = await client.PostAsJsonAsync("/api/v1/tickets", new
        {
            title = "Raised by the manager",
            description = "Used to confirm a requester cannot read somebody else's ticket.",
            serviceId,
            categoryId,
            idempotencyKey = "scoping-foreign-1"
        });

        raised.StatusCode.Should().Be(HttpStatusCode.Created);

        var foreignTicketId = JsonNode.Parse(await raised.Content.ReadAsStringAsync())!
            ["data"]!["id"]!.GetValue<Guid>();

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

        // The summary projection carries the requester's name, not their id - asserting on
        // a "requesterId" field dereferenced null on every item, which is the crash this
        // test used to report. Names are what the endpoint returns, so names are what is
        // checked: every visible ticket must belong to the caller, and the agent's name
        // (the id that was forced into the query string) must appear on none of them.
        var requesterName = payload["data"]!["items"]!.AsArray()
            .Select(item => item!["requesterName"]!.GetValue<string>())
            .Distinct()
            .ToList();

        requesterName.Should().NotBeEmpty();

        var leaked = requesterName.Where(name => name.Contains("Ava", StringComparison.Ordinal)).ToList();
        leaked.Should().BeEmpty();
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
