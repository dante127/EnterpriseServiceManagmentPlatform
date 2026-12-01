using FluentAssertions;
using Xunit;

namespace ServiceManagement.UnitTests.Smoke;

/// <summary>
/// The cheapest test in the suite, deliberately first alphabetically by class name in the
/// runner's default order. It exists so that a run which produces no test results at all
/// can be told apart from a run whose tests fail: if this one reports, the host works and
/// the problem is elsewhere; if even this produces nothing, the runner itself is failing.
/// </summary>
public class AaaDiagnosticTests
{
    [Fact]
    public void The_test_host_can_run_a_test_at_all()
    {
        (1 + 1).Should().Be(2);
    }
}
