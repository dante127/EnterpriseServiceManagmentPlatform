using Serilog;
using Serilog.Events;
using ServiceManagement.Api.Extensions;
using ServiceManagement.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Structured logging: console for containers, rolling file for local runs.
builder.Host.UseSerilog((context, services, loggerConfiguration) => loggerConfiguration
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "ServiceManagement.Api")
    .Enrich.WithProperty("Environment", context.HostingEnvironment.EnvironmentName)
    .WriteTo.Console(
        outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File(
        path: "logs/api-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14));

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApiLayer(builder.Configuration);

var app = builder.Build();

var databaseReady = await app.InitialiseDatabaseAsync();

// `--migrate-only` turns the image into a one-shot migration job: apply the schema, then
// exit with a meaningful status instead of serving. docker-compose uses it for the
// `migrate` service, so the API never races a second replica over the same migration, and
// an orchestrator can gate the API on this job finishing successfully.
if (args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase))
{
    if (!databaseReady)
    {
        // Never exit 0 here: the API is gated on this job, so a silent success would let
        // it start against a schema the migration run never managed to apply.
        app.Logger.LogCritical("Migration-only run could not reach the database; exiting with a failure status.");
        return 1;
    }

    app.Logger.LogInformation("Migration-only run complete; exiting without starting the web host.");
    return 0;
}

app.UseApiLayer();

app.Logger.LogInformation(
    "{ApplicationName} started in {Environment}.",
    "Service Management API",
    app.Environment.EnvironmentName);

await app.RunAsync();

return 0;

/// <summary>Exposed so integration/API tests can boot the real host.</summary>
public partial class Program
{
}
