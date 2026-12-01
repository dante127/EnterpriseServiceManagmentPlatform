using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ServiceManagement.Api;

namespace ServiceManagement.ApiTests.Infrastructure;

/// <summary>
/// Boots the real API host with WebApplicationFactory. Migrations, background
/// jobs and Redis are disabled so smoke tests run without infrastructure.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    /// <summary>
    /// Placeholder used when a test does not supply a real database. No test that
    /// needs a database runs without a container, so this is never connected to.
    /// </summary>
    private const string FallbackConnectionString =
        "Server=localhost,1433;Database=ServiceManagementApiTests;User Id=sa;"
        + "Pwd=IntegrationOnly1!;TrustServerCertificate=True;Connect Timeout=2";

    public string? DatabaseConnectionString { get; set; }

    /// <summary>
    /// Environment the host boots in. Defaults to <c>Testing</c>; the operational tests
    /// override it to assert environment-dependent behaviour such as the Swagger gate.
    /// </summary>
    public string EnvironmentName { get; set; } = "Testing";

    /// <summary>Extra configuration applied on top of the defaults.</summary>
    public Dictionary<string, string?> ConfigurationOverrides { get; } = new();

    public string JwtSigningKey { get; set; } =
        "api-test-signing-key-that-is-long-enough-1234567890";

    /// <summary>Overridable so the lockout tests can use a short threshold.</summary>
    public int MaxFailedLoginAttempts { get; set; } = 5;

    /// <summary>Overridable so the lockout tests can use a short window.</summary>
    public int LockoutMinutes { get; set; } = 15;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = DatabaseConnectionString ?? FallbackConnectionString,

                ["Database:ApplyMigrationsOnStartup"] = "false",
                ["BackgroundJobs:Enabled"] = "false",
                ["Redis:Enabled"] = "false",
                ["Notifications:EmailEnabled"] = "false",

                // The stamp check reads the user table on every authenticated request, so it
                // is disabled for the smoke tests that boot without a database. The lifecycle
                // test has a real database and therefore leaves it enabled.
                ["SecurityStamp:Enabled"] = DatabaseConnectionString is null ? "false" : "true",

                ["Jwt:Issuer"] = "ServiceManagement.Api.Tests",
                ["Jwt:Audience"] = "ServiceManagement.Tests",
                ["Jwt:SigningKey"] = JwtSigningKey,
                ["Jwt:AccessTokenMinutes"] = "30",

                ["Auth:MaxFailedLoginAttempts"] = MaxFailedLoginAttempts.ToString(),
                ["Auth:LockoutMinutes"] = LockoutMinutes.ToString(),

                // Rate limiting is per partition and would otherwise trip across the
                // attempts these tests make on purpose.
                ["RateLimit:PermitsPerWindow"] = "1000",

                ["Cors:AllowedOrigins:0"] = "http://localhost:5173"
            });

            // Declared after the defaults so a test can override any of them.
            configuration.AddInMemoryCollection(ConfigurationOverrides);
        });
    }

    /// <summary>Client that already carries a correlation id header.</summary>
    public HttpClient CreateClientWithCorrelationHeader()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-Id", Guid.CreateVersion7().ToString());
        return client;
    }
}
