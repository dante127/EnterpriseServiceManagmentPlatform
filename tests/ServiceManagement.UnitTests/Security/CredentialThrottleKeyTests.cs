using FluentAssertions;
using ServiceManagement.Application.Common.Security;

namespace ServiceManagement.UnitTests.Security;

/// <summary>
/// The credential rate limiter partitions on this key. It has to be per-account as well as
/// per-address, stable under casing/whitespace changes, and must not put an e-mail address
/// into a value that ends up in memory dumps or logs.
/// </summary>
public class CredentialThrottleKeyTests
{
    [Fact]
    public void Different_addresses_do_not_share_a_partition()
    {
        CredentialThrottleKey.For("203.0.113.10", "ada@example.com")
            .Should()
            .NotBe(CredentialThrottleKey.For("203.0.113.11", "ada@example.com"));
    }

    [Fact]
    public void The_same_address_attacking_two_accounts_gets_two_partitions()
    {
        CredentialThrottleKey.For("203.0.113.10", "ada@example.com")
            .Should()
            .NotBe(CredentialThrottleKey.For("203.0.113.10", "grace@example.com"));
    }

    [Fact]
    public void Casing_and_whitespace_do_not_reset_the_counter()
    {
        var canonical = CredentialThrottleKey.For("203.0.113.10", "ada@example.com");

        CredentialThrottleKey.For("203.0.113.10", "  ADA@Example.COM ").Should().Be(canonical);
    }

    [Fact]
    public void The_account_is_not_recoverable_from_the_key()
    {
        var key = CredentialThrottleKey.For("203.0.113.10", "ada@example.com");

        key.Should().NotContain("ada");
        key.Should().NotContain("example.com");
        key.Should().StartWith("203.0.113.10|");
    }

    [Fact]
    public void A_request_without_an_account_still_gets_a_partition()
    {
        CredentialThrottleKey.For("203.0.113.10", null)
            .Should()
            .Be($"203.0.113.10|{CredentialThrottleKey.AnonymousPartition}");

        CredentialThrottleKey.For(null, null)
            .Should()
            .Be($"unknown|{CredentialThrottleKey.AnonymousPartition}");
    }
}
