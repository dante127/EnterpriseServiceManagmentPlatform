using System.Text.Json.Nodes;
using FluentAssertions;
using ServiceManagement.Infrastructure.Auditing;
using Xunit;

namespace ServiceManagement.UnitTests.Auditing;

/// <summary>
/// The audit trail is the one place a credential must never appear, so redaction is
/// tested as a security boundary rather than a formatting detail.
///
/// These tests cover a real defect: the redactor only recursed into JSON <b>objects</b>,
/// so any value nested inside an array - <c>{"users":[{"password":"..."}]}</c> - was
/// persisted verbatim.
/// </summary>
public class AuditRedactionTests
{
    [Theory]
    [InlineData("password")]
    [InlineData("newPassword")]
    [InlineData("PasswordHash")]
    [InlineData("refreshToken")]
    [InlineData("apiSecret")]
    [InlineData("clientSecret")]
    [InlineData("signingKey")]
    [InlineData("connectionString")]
    public void A_sensitive_property_is_replaced(string propertyName)
    {
        var json = new JsonObject { [propertyName] = "super-secret-value" }.ToJsonString();

        var redacted = AuditService.Redact(json);

        redacted.Should().NotContain("super-secret-value");
        redacted.Should().Contain("***redacted***");
    }

    [Fact]
    public void A_sensitive_property_nested_in_an_object_is_replaced()
    {
        var json = """{"user":{"credentials":{"password":"hunter2"}},"ticketId":"abc"}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("hunter2");
        redacted.Should().Contain("abc", "non-sensitive siblings must survive");
    }

    [Fact]
    public void A_sensitive_property_inside_an_array_is_replaced()
    {
        // The regression this test exists for.
        var json = """{"users":[{"userName":"a","password":"hunter2"}]}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("hunter2");
        redacted.Should().Contain("***redacted***");
        redacted.Should().Contain("a", "the non-sensitive sibling must survive");
    }

    [Fact]
    public void A_sensitive_property_in_an_array_of_arrays_is_replaced()
    {
        var json = """{"rows":[[{"token":"abc123"}]]}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("abc123");
        redacted.Should().Contain("***redacted***");
    }

    [Fact]
    public void A_sensitive_property_nested_under_an_array_of_objects_is_replaced()
    {
        var json = """{"sessions":[{"id":1,"details":{"refreshToken":"abc"}}]}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("\"abc\"");
        redacted.Should().Contain("***redacted***");
    }

    [Fact]
    public void Non_sensitive_values_are_left_alone()
    {
        var json = """{"title":"Laptop is broken","priorityId":3,"nested":{"note":"ok"}}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().Be(json);
    }

    [Fact]
    public void A_top_level_array_is_handled()
    {
        var json = """[{"password":"hunter2"},{"note":"keep me"}]""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("hunter2");
        redacted.Should().Contain("keep me");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_payload_is_returned_unchanged(string? json)
    {
        AuditService.Redact(json).Should().Be(json);
    }

    [Fact]
    public void A_non_json_payload_is_returned_unchanged()
    {
        // Mangling an opaque value would be worse than leaving it: the caller asked for
        // audit fidelity, not best-effort parsing.
        const string notJson = "just a free-text note, not JSON";

        AuditService.Redact(notJson).Should().Be(notJson);
    }

    [Fact]
    public void A_json_scalar_is_returned_unchanged()
    {
        AuditService.Redact("\"a scalar\"").Should().Be("\"a scalar\"");
    }

    [Fact]
    public void A_deeply_nested_secret_is_still_replaced()
    {
        var json = """{"a":[{"b":[{"c":{"d":[{"password":"deep"}]}}]}]}""";

        var redacted = AuditService.Redact(json)!;

        redacted.Should().NotContain("deep");
        redacted.Should().Contain("***redacted***");
    }
}
