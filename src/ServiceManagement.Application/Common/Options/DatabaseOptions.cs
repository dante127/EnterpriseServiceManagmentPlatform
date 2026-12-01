namespace ServiceManagement.Application.Common.Options;

/// <summary>Strongly typed database configuration (non-secret knobs only).</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public int CommandTimeoutSeconds { get; set; } = 30;

    public bool EnableSensitiveDataLogging { get; set; }

    public int MaxRetryCount { get; set; } = 3;

    public int MaxRetryDelaySeconds { get; set; } = 10;

    /// <summary>
    /// When true the API applies pending EF migrations on startup. Defaults to false: with
    /// more than one replica, concurrent <c>MigrateAsync</c> calls fight over schema locks,
    /// and a rolling deployment should not race a migration. Prefer applying migrations as
    /// a separate deployment step (see docker-compose.yml, which runs it once via the
    /// "migrate" service). The local Compose stack and tests opt in explicitly.
    /// </summary>
    public bool ApplyMigrationsOnStartup { get; set; }

    /// <summary>
    /// Seeds the development reference data (roles, catalog, demo users) on startup.
    /// Off by default, and only ever honoured outside Production - a seeded admin with a
    /// documented password must never exist in a real environment.
    /// </summary>
    public bool SeedOnStartup { get; set; }

    /// <summary>
    /// How long startup waits for the database before giving up, so a cold container does
    /// not crash-loop while SQL Server is still booting.
    /// </summary>
    public int StartupConnectTimeoutSeconds { get; set; } = 0;
}
