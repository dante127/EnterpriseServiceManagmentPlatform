namespace ServiceManagement.Application.Common.Security;

/// <summary>
/// Builds the partition key used to throttle credential endpoints.
///
/// Throttling on the client IP alone is not enough: a distributed attempt against one
/// account gets a fresh bucket per address, and (before forwarded headers are trusted)
/// every caller behind a proxy shares a single bucket. The key therefore combines the
/// address with the *account being targeted*, normalised the same way the login handler
/// normalises it so casing or surrounding whitespace cannot be used to reset the counter.
///
/// The value is hashed: the limiter keeps keys in memory and logs them, and an e-mail
/// address should not end up in either.
/// </summary>
public static class CredentialThrottleKey
{
    /// <summary>Partition key for a request that does not name an account.</summary>
    public const string AnonymousPartition = "anonymous";

    /// <summary>
    /// Returns <c>{ip}|{account}</c> with the account hashed, or the address alone when no
    /// account was supplied. Null/blank inputs degrade to <see cref="AnonymousPartition"/>
    /// rather than throwing: this runs inside the rate-limiter, where an exception would
    /// take the whole endpoint down.
    /// </summary>
    public static string For(string? ipAddress, string? email)
    {
        var address = string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress.Trim();

        if (string.IsNullOrWhiteSpace(email))
        {
            return $"{address}|{AnonymousPartition}";
        }

        return $"{address}|{HashAccount(email)}";
    }

    /// <summary>Normalises and hashes an account identifier (SHA-256, hex, truncated).</summary>
    public static string HashAccount(string email)
    {
        var normalized = email.Trim().ToLowerInvariant();

        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized));

        return Convert.ToHexString(digest)[..32];
    }
}
