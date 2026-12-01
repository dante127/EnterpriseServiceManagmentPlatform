namespace ServiceManagement.Api.Configuration;

/// <summary>
/// Credential-endpoint throttling limits. Kept in configuration so an environment with a
/// legitimate burst (a shared corporate NAT, a kiosk) can be tuned without a rebuild.
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// <summary>Length of the fixed window, in minutes.</summary>
    public int WindowMinutes { get; set; } = 1;

    /// <summary>
    /// Permits per window per partition. The partition is the client address combined with
    /// the targeted account, so one noisy account cannot exhaust everybody else's budget.
    /// </summary>
    public int PermitsPerWindow { get; set; } = 10;
}
