using FluentAssertions;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Identity;
using ServiceManagement.Infrastructure.Security;

namespace ServiceManagement.UnitTests.Security;

/// <summary>
/// Guards the fail-loudly checks on the JWT signing key. The placeholder that ships in
/// appsettings.json is longer than the minimum length, so a pure length check would let a
/// deployment sign production tokens with a key that is public in source control.
/// </summary>
public class JwtSigningKeyTests
{
    private const string CommittedPlaceholder = "__SET_VIA_USER_SECRETS_OR_ENV__MIN_32_CHARACTERS__";

    private const string UsableKey = "api-test-signing-key-that-is-long-enough-1234567890";

    [Fact]
    public void The_committed_placeholder_is_long_enough_to_pass_a_length_check()
    {
        // Documents why a length check alone is not enough.
        CommittedPlaceholder.Length.Should().BeGreaterThan(32);
        JwtTokenService.IsPlaceholder(CommittedPlaceholder).Should().BeTrue();
    }

    [Fact]
    public void The_double_underscore_placeholder_convention_is_rejected()
    {
        JwtTokenService.IsPlaceholder("__REPLACE_ME__").Should().BeTrue();
    }

    [Fact]
    public void A_real_key_is_not_reported_as_a_placeholder()
    {
        JwtTokenService.IsPlaceholder(UsableKey).Should().BeFalse();
    }

    [Fact]
    public void Issuing_a_token_with_the_placeholder_fails_loudly()
    {
        var service = CreateService(CommittedPlaceholder);

        var act = () => service.CreateAccessToken(CreateUser(), [], []);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*placeholder*");
    }

    [Fact]
    public void Issuing_a_token_with_a_short_key_fails_loudly()
    {
        var service = CreateService("too-short");

        var act = () => service.CreateAccessToken(CreateUser(), [], []);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*at least*");
    }

    [Fact]
    public void A_configured_key_produces_a_usable_token()
    {
        var service = CreateService(UsableKey);

        var token = service.CreateAccessToken(CreateUser(), ["Agent"], ["tickets.read"]);

        token.Token.Should().NotBeNullOrWhiteSpace();
        token.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    private static JwtTokenService CreateService(string signingKey)
        => new(Options.Create(new JwtOptions
        {
            Issuer = "ServiceManagement.Api.Tests",
            Audience = "ServiceManagement.Tests",
            SigningKey = signingKey
        }));

    private static User CreateUser()
        => new("ada@example.com", "ada", "Ada", "Lovelace", "hash");
}
