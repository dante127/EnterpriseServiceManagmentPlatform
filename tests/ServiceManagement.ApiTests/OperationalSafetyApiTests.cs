using System.Net;
using FluentAssertions;
using ServiceManagement.ApiTests.Infrastructure;
using Xunit;

namespace ServiceManagement.ApiTests;

/// <summary>
/// Pins the deployment-sensitive defaults that are easy to regress: the OpenAPI document
/// enumerates the administrative surface, so serving it in Production must be a deliberate
/// decision rather than something that happens because nobody switched it off.
/// </summary>
public class OperationalSafetyApiTests
{
    [Fact]
    public async Task Swagger_is_not_served_in_Production_by_default()
    {
        using var factory = new ApiFactory { EnvironmentName = "Production" };

        using var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Swagger_is_served_in_Production_when_it_is_switched_on()
    {
        using var factory = new ApiFactory { EnvironmentName = "Production" };
        factory.ConfigurationOverrides["Swagger:Enabled"] = "true";

        using var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");

        response.IsSuccessStatusCode.Should().BeTrue(
            "an operator who enables Swagger deliberately must get the document");
    }

    [Fact]
    public async Task Swagger_is_on_outside_Production_so_a_developer_keeps_the_UI()
    {
        using var factory = new ApiFactory { EnvironmentName = "Development" };

        using var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");

        response.IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public async Task The_api_does_not_migrate_a_database_nobody_asked_it_to_touch()
    {
        // Defaults are off, and this host has no reachable database. If startup still tried
        // to migrate, the readiness check would be irrelevant because the host would throw
        // instead of booting.
        using var factory = new ApiFactory();
        factory.ConfigurationOverrides["Database:ApplyMigrationsOnStartup"] = "false";
        factory.ConfigurationOverrides["Database:SeedOnStartup"] = "false";

        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
