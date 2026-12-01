namespace ServiceManagement.Application.Common.Options;

/// <summary>
/// Controls the security stamp (token revocation) check performed on every
/// authenticated request.
/// </summary>
public sealed class SecurityStampOptions
{
    public const string SectionName = "SecurityStamp";

    /// <summary>
    /// When false, access tokens are accepted until they expire without checking the
    /// account's current stamp. Only appropriate for tests that do not model accounts.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How long a user's stamp is cached. Bounds the delay between a stamp rotation and
    /// the rejection of tokens issued before it; call sites that rotate the stamp also
    /// evict the cache entry, so the practical delay is zero for password changes and
    /// deactivations performed through the API.
    /// </summary>
    public int CacheSeconds { get; set; } = 30;
}
