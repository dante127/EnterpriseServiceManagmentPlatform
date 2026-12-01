using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Identity;

using ServiceManagement.Application.Common.Security;

namespace ServiceManagement.Infrastructure.Security;

/// <summary>
/// Issues short-lived, signed access tokens and opaque refresh tokens.
/// Refresh tokens are handed to the client once and stored only as a SHA-256
/// hash, so the database never contains a usable credential.
/// </summary>
public sealed class JwtTokenService : IJwtTokenService
{
    private const int MinimumSigningKeyLength = 32;

    /// <summary>
    /// The placeholder shipped in <c>appsettings.json</c>. It is long enough to satisfy
    /// a pure length check, so accepting it would let a deployment sign tokens with a key
    /// that is public in source control.
    /// </summary>
    private const string CommittedPlaceholderKey =
        "__SET_VIA_USER_SECRETS_OR_ENV__MIN_32_CHARACTERS__";

    private readonly JwtOptions _options;

    public JwtTokenService(IOptions<JwtOptions> options)
    {
        _options = options.Value;
    }

    public AccessTokenResult CreateAccessToken(
        User user,
        IEnumerable<string> roles,
        IEnumerable<string> permissions)
    {
        var signingKey = ResolveSigningKey();

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.Email, user.Email),
            new(PermissionClaims.SecurityStamp, user.SecurityStamp)
        };

        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(permissions.Select(permission => new Claim(PermissionClaims.Permission, permission)));

        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, _options.AccessTokenMinutes));

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: DateTime.UtcNow,
            expires: expiresAt.UtcDateTime,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(signingKey),
                SecurityAlgorithms.HmacSha256));

        // Outbound claim mapping is disabled deliberately.
        //
        // By default the handler rewrites well-known claim types on the way out: "sub"
        // becomes ".../claims/nameidentifier", and custom names can be mapped too. The
        // reader in the JwtBearer events looks claims up by the short name it issued, so
        // once a claim was remapped that lookup returned null and every token was treated
        // as stale - a 401 on every authenticated request. Writing the claims exactly as
        // they are named here keeps the token and the reader in agreement.
        var handler = new JwtSecurityTokenHandler { OutboundClaimTypeMap = new Dictionary<string, string>() };

        return new AccessTokenResult(handler.WriteToken(token), expiresAt);
    }

    public string CreateRefreshToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    public string HashRefreshToken(string refreshToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
    }

    private byte[] ResolveSigningKey()
    {
        var signingKey = _options.SigningKey;

        if (string.IsNullOrWhiteSpace(signingKey) ||
            signingKey.Length < MinimumSigningKeyLength)
        {
            throw new InvalidOperationException(
                $"Jwt:SigningKey must be configured with at least {MinimumSigningKeyLength} characters. " +
                "Provide it through environment variables or user secrets - never in source control.");
        }

        if (IsPlaceholder(signingKey))
        {
            throw new InvalidOperationException(
                "Jwt:SigningKey still holds the placeholder value committed to appsettings.json. " +
                "Set a real random key through environment variables or user secrets.");
        }

        return Encoding.UTF8.GetBytes(signingKey);
    }

    /// <summary>
    /// Rejects keys that are recognisably not real secrets: the committed placeholder and
    /// the <c>__NAME__</c> convention used by the example configuration files.
    /// </summary>
    public static bool IsPlaceholder(string signingKey)
        => string.Equals(signingKey.Trim(), CommittedPlaceholderKey, StringComparison.Ordinal)
            || (signingKey.StartsWith("__", StringComparison.Ordinal)
                && signingKey.EndsWith("__", StringComparison.Ordinal));
}
