using FluentAssertions;
using ServiceManagement.Application.Common.Security;
using ServiceManagement.Domain.Constants;

namespace ServiceManagement.UnitTests.Security;

/// <summary>
/// Guards the visibility rule that keeps a requester inside their own tickets while
/// agents keep organisation-wide access. Without it every holder of <c>tickets.read</c>
/// could list the whole organisation's tickets.
/// </summary>
public class TicketAccessPolicyTests
{
    private static readonly Guid Caller = Guid.CreateVersion7();

    private static readonly Guid SomebodyElse = Guid.CreateVersion7();

    [Fact]
    public void A_requester_is_scoped_to_their_own_tickets()
    {
        string[] permissions = [Permissions.TicketsRead, Permissions.TicketsCreate, Permissions.TicketsComment];

        TicketAccessPolicy.CanReadAllTickets(permissions).Should().BeFalse();
        TicketAccessPolicy.VisibleRequesterScope(permissions, Caller).Should().Be(Caller);
        TicketAccessPolicy.CanReadTicket(permissions, Caller, SomebodyElse).Should().BeFalse();
        TicketAccessPolicy.CanReadTicket(permissions, Caller, Caller).Should().BeTrue();
    }

    [Theory]
    [InlineData(Permissions.TicketsAssign)]
    [InlineData(Permissions.TicketsManage)]
    [InlineData(Permissions.TicketsUpdate)]
    [InlineData(Permissions.ReportsRead)]
    public void An_agent_permission_grants_organisation_wide_visibility(string permission)
    {
        string[] permissions = [Permissions.TicketsRead, permission];

        TicketAccessPolicy.CanReadAllTickets(permissions).Should().BeTrue();
        TicketAccessPolicy.VisibleRequesterScope(permissions, Caller).Should().BeNull();
        TicketAccessPolicy.CanReadTicket(permissions, Caller, SomebodyElse).Should().BeTrue();
    }

    [Fact]
    public void A_requester_may_not_raise_a_ticket_for_somebody_else()
    {
        string[] requester = [Permissions.TicketsRead, Permissions.TicketsCreate];

        TicketAccessPolicy.CanActForOtherRequesters(requester).Should().BeFalse();
        TicketAccessPolicy.CanActForOtherRequesters([Permissions.TicketsRead, Permissions.TicketsManage])
            .Should()
            .BeTrue();
    }

    [Fact]
    public void Internal_comments_stay_agent_only()
    {
        TicketAccessPolicy.CanViewInternalComments([Permissions.TicketsCommentInternal]).Should().BeTrue();
        TicketAccessPolicy.CanViewInternalComments([Permissions.TicketsComment]).Should().BeFalse();
    }
}
