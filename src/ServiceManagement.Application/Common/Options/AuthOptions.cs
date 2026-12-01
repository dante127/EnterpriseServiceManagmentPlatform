namespace ServiceManagement.Application.Common.Options;

/// <summary>Strongly typed authentication configuration.</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public int RefreshTokenDays { get; set; } = 7;

    /// <summary>
    /// Maximum number of active refresh tokens retained per user. A new login revokes the
    /// oldest ones beyond this cap.
    /// </summary>
    public int MaxRefreshTokensPerUser { get; set; } = 10;

    /// <summary>
    /// Consecutive failed sign-ins before the account is locked. Zero disables the lockout,
    /// in which case the credential rate limiter is the only protection.
    /// </summary>
    public int MaxFailedLoginAttempts { get; set; } = 5;

    /// <summary>How long an account stays locked after reaching the failure threshold.</summary>
    public int LockoutMinutes { get; set; } = 15;
}
