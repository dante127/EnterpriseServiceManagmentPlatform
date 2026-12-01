using FluentAssertions;
using ServiceManagement.Application.Common.Options;
using Xunit;

namespace ServiceManagement.UnitTests.Configuration;

/// <summary>
/// Audit retention destroys security-relevant history, so the guard rail around it is
/// tested like a security boundary: a mistyped environment variable must not be able to
/// wipe the audit trail.
/// </summary>
public class RetentionOptionsTests
{
    [Fact]
    public void The_default_keeps_a_year_of_audit_history()
    {
        new RetentionOptions().EffectiveAuditLogDays.Should().Be(365);
    }

    [Theory]
    [InlineData(365)]
    [InlineData(90)]
    [InlineData(30)]
    public void A_valid_window_is_applied_as_configured(int days)
    {
        new RetentionOptions { AuditLogDays = days }.EffectiveAuditLogDays.Should().Be(days);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(29)]
    public void A_window_below_the_floor_is_raised_to_it(int configured)
    {
        // The point: `Retention__AuditLogDays=1` must not delete a year of audit history.
        new RetentionOptions { AuditLogDays = configured }
            .EffectiveAuditLogDays.Should().Be(RetentionOptions.MinimumAuditLogDays);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-365)]
    public void A_non_positive_window_disables_purging_entirely(int configured)
    {
        // 0 and negatives both mean "keep forever" rather than "delete everything".
        new RetentionOptions { AuditLogDays = configured }.EffectiveAuditLogDays.Should().Be(0);
    }

    [Fact]
    public void Delivered_outbox_messages_are_kept_for_a_week_by_default()
    {
        new RetentionOptions().ProcessedOutboxDays.Should().Be(7);
    }

    [Fact]
    public void The_floor_is_a_month()
    {
        RetentionOptions.MinimumAuditLogDays.Should().Be(30);
    }
}
