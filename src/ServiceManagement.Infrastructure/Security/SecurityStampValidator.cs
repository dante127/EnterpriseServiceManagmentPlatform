using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Caching;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Infrastructure.Persistence;

namespace ServiceManagement.Infrastructure.Security;

/// <summary>
/// Validates the security stamp claim of an access token against the database, so a
/// token issued before a stamp rotation (password change, deactivation) stops working
/// immediately instead of at its expiry.
///
/// The account state is cached briefly to keep the check off the hot path. Sign-out
/// style operations evict the entry through <see cref="CacheKeys.SecurityStamp"/>, so
/// the only lag is the cache lifetime, and only for rotations performed out of process.
/// </summary>
public sealed class SecurityStampValidator : ISecurityStampValidator
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ICacheService _cache;
    private readonly SecurityStampOptions _options;

    public SecurityStampValidator(
        ApplicationDbContext dbContext,
        ICacheService cache,
        IOptions<SecurityStampOptions> options)
    {
        _dbContext = dbContext;
        _cache = cache;
        _options = options.Value;
    }

    public async Task<bool> IsTokenStillValidAsync(
        Guid userId,
        string? tokenSecurityStamp,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(tokenSecurityStamp))
        {
            return false;
        }

        var cacheKey = CacheKeys.SecurityStamp(userId);

        var account = await _cache.GetAsync<SecurityStampAccountState>(cacheKey, cancellationToken);

        if (account is null)
        {
            account = await _dbContext.Users
                .AsNoTracking()
                .Where(user => user.Id == userId)
                .Select(user => new SecurityStampAccountState(user.SecurityStamp, user.IsActive))
                .FirstOrDefaultAsync(cancellationToken);

            // Only cache a hit: a token for a user that no longer exists must not create
            // an entry that hides the user if the row is restored.
            if (account is not null)
            {
                await _cache.SetAsync(
                    cacheKey,
                    account,
                    TimeSpan.FromSeconds(Math.Max(1, _options.CacheSeconds)),
                    cancellationToken);
            }
        }

        return account is not null
            && account.IsActive
            && string.Equals(account.SecurityStamp, tokenSecurityStamp, StringComparison.Ordinal);
    }
}

/// <summary>
/// The part of an account that decides whether a token is still accepted. Public and
/// flat so it round-trips through the JSON-serialising distributed cache.
/// </summary>
public sealed record SecurityStampAccountState(string SecurityStamp, bool IsActive);
