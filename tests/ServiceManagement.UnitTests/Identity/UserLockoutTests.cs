using FluentAssertions;
using ServiceManagement.Domain.Identity;

namespace ServiceManagement.UnitTests.Identity;

/// <summary>
/// Per-account lockout. The credential rate limiter alone cannot stop a distributed
/// attempt against one account, so the account itself has to stop accepting passwords.
/// </summary>
public class UserLockoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    [Fact]
    public void A_fresh_account_is_not_locked_out()
    {
        var user = CreateUser();

        user.IsLockedOut(Now).Should().BeFalse();
        user.FailedLoginCount.Should().Be(0);
    }

    [Fact]
    public void The_account_locks_only_when_the_threshold_is_reached()
    {
        var user = CreateUser();

        for (var attempt = 1; attempt < 5; attempt++)
        {
            user.RegisterFailedLogin(Now, maxFailedAttempts: 5, LockoutDuration).Should().BeNull();
            user.IsLockedOut(Now).Should().BeFalse();
        }

        var lockedUntil = user.RegisterFailedLogin(Now, maxFailedAttempts: 5, LockoutDuration);

        lockedUntil.Should().Be(Now.Add(LockoutDuration));
        user.IsLockedOut(Now).Should().BeTrue();
    }

    [Fact]
    public void The_lockout_expires_on_its_own()
    {
        var user = CreateUser();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            user.RegisterFailedLogin(Now, maxFailedAttempts: 5, LockoutDuration);
        }

        user.IsLockedOut(Now.AddMinutes(14)).Should().BeTrue();
        user.IsLockedOut(Now.AddMinutes(15)).Should().BeFalse();
    }

    [Fact]
    public void A_successful_login_clears_the_counter_and_the_lockout()
    {
        var user = CreateUser();

        user.RegisterFailedLogin(Now, maxFailedAttempts: 5, LockoutDuration);

        user.RecordLogin(Now.AddMinutes(1));

        user.FailedLoginCount.Should().Be(0);
        user.LockoutEndsAt.Should().BeNull();
        user.LastLoginAt.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void Clearing_an_elapsed_lockout_resets_the_counter()
    {
        var user = CreateUser();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            user.RegisterFailedLogin(Now, maxFailedAttempts: 5, LockoutDuration);
        }

        user.ClearLockout();

        user.FailedLoginCount.Should().Be(0);
        user.IsLockedOut(Now).Should().BeFalse();
    }

    private static User CreateUser()
        => new("ada@example.com", "ada", "Ada", "Lovelace", "hash");
}
