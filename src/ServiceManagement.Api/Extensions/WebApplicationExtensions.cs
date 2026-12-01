using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using ServiceManagement.Api.Configuration;
using ServiceManagement.Api.Extensions;
using ServiceManagement.Api.Middleware;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;

namespace ServiceManagement.Api.Extensions;

/// <summary>Pipeline construction and startup data initialisation.</summary>
public static class WebApplicationExtensions
{
    public static WebApplication UseApiLayer(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Resolve the real client address before anything reads Connection.RemoteIpAddress:
        // rate limiting partitions on it and the audit trail records it. Trust is limited to
        // the configured proxies/networks, so a spoofed X-Forwarded-For is ignored.
        app.UseForwardedHeaders(
            ForwardedHeadersConfiguration.Apply(new ForwardedHeadersOptions(), app.Configuration));

        // Correlation id first so every later component (and the audit trail) can use it.
        app.UseMiddleware<CorrelationIdMiddleware>();

        app.UseExceptionHandler();

        app.UseSerilogRequestLogging();

        // The OpenAPI document describes every route, including the administrative ones,
        // so it is only exposed outside Production. Enable it deliberately in a production
        // deployment with Swagger:Enabled=true if the API surface is meant to be public.
        if (app.Configuration.GetValue("Swagger:Enabled", !app.Environment.IsProduction()))
        {
            app.UseSwagger();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/swagger/v1/swagger.json", "Service Management API v1");
                options.DocumentTitle = "Service Management Platform API";
            });
        }

        app.UseCors(ServiceCollectionExtensions.CorsPolicyName);

        // Must run before the limiter: the credential partition key is read from the
        // request body, and that read has to happen asynchronously.
        app.UseMiddleware<RequestAccountCaptureMiddleware>();

        app.UseRateLimiter();

        app.UseAuthentication();
        app.UseAuthorization();

        app.MapControllers();

        // Unmatched routes answer with the same envelope as everything else.
        app.MapFallback(context =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json";

            return context.Response.WriteAsJsonAsync(new
            {
                success = false,
                data = (object?)null,
                message = $"No endpoint matches {context.Request.Method} {context.Request.Path}.",
                errors = Array.Empty<object>()
            });
        });

        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = WriteHealthReportAsync
        });

        // Liveness: the process is up. No dependency is checked.
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = _ => false,
            ResponseWriter = WriteHealthReportAsync
        });

        // Readiness: SQL Server and Redis must both be reachable.
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("ready"),
            ResponseWriter = WriteHealthReportAsync
        });

        return app;
    }

    /// <summary>
    /// Applies pending migrations and seeds reference data, but only when the deployment
    /// asks for it.
    ///
    /// Both steps are opt-in (and seeding is refused in Production) because they are not
    /// safe to run from every replica: concurrent <c>MigrateAsync</c> calls contend on
    /// schema locks, and a seeded demo admin must never exist in a real environment. The
    /// local Compose stack runs migrations once through a dedicated "migrate" service.
    /// <c>EnsureCreated</c> is deliberately not used: the schema is versioned.
    /// </summary>
    /// <returns>
    /// False when requested work was skipped because SQL Server never became reachable, so
    /// a migration-only run can exit non-zero instead of reporting success it did not have.
    /// </returns>
    public static async Task<bool> InitialiseDatabaseAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;

        var databaseOptions = services.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        var shouldMigrate = databaseOptions.ApplyMigrationsOnStartup;
        var shouldSeed = databaseOptions.SeedOnStartup && !app.Environment.IsProduction();

        if (!shouldMigrate && !shouldSeed)
        {
            return true;
        }

        var logger = services.GetRequiredService<ILogger<WebApplication>>();

        if (databaseOptions.SeedOnStartup && app.Environment.IsProduction())
        {
            logger.LogWarning(
                "Database:SeedOnStartup is set but the environment is Production; seeding is skipped so the documented development credentials can never be created.");
        }

        var dbContext = services.GetRequiredService<ApplicationDbContext>();

        // Wait for the database instead of crash-looping: on a cold stack the API often
        // starts before SQL Server has finished booting.
        if (databaseOptions.StartupConnectTimeoutSeconds > 0 &&
            !await WaitForDatabaseAsync(dbContext, logger, databaseOptions.StartupConnectTimeoutSeconds))
        {
            logger.LogCritical(
                "SQL Server was not reachable within {Timeout}s; starting anyway so the readiness probe reports the failure instead of the process exiting.",
                databaseOptions.StartupConnectTimeoutSeconds);
            return false;
        }

        try
        {
            if (shouldMigrate)
            {
                logger.LogInformation("Applying pending EF Core migrations.");

                await dbContext.Database.MigrateAsync();
            }

            if (shouldSeed)
            {
                await DatabaseSeeder.SeedAsync(
                    dbContext,
                    services.GetRequiredService<IPasswordHasher>(),
                    services.GetRequiredService<IDateTimeProvider>());

                logger.LogInformation("Development seed data verified.");
            }
        }
        catch (Exception exception)
        {
            logger.LogCritical(
                exception,
                "Database initialisation failed. Verify the connection string and that SQL Server is reachable.");
            throw;
        }

        return true;
    }

    /// <summary>Polls the database until it answers or the timeout elapses.</summary>
    private static async Task<bool> WaitForDatabaseAsync(
        ApplicationDbContext dbContext,
        // Qualified: `using Serilog;` in this file brings Serilog.ILogger into scope, so the
        // unqualified name is ambiguous.
        Microsoft.Extensions.Logging.ILogger logger,
        int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (await dbContext.Database.CanConnectAsync())
                {
                    return true;
                }
            }
            catch (Exception exception)
            {
                logger.LogInformation(
                    exception,
                    "Database not reachable yet; retrying until the startup timeout elapses.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        return false;
    }

    private static Task WriteHealthReportAsync(HttpContext context, Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport report)
    {
        context.Response.ContentType = "application/json";

        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                durationMs = entry.Value.Duration.TotalMilliseconds,
                description = entry.Value.Description
            })
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
