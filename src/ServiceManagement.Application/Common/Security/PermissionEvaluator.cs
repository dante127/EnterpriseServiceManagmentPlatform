using ServiceManagement.Domain.Constants;

namespace ServiceManagement.Application.Common.Security;

/// <summary>
/// Pure permission logic, extracted so it can be unit tested without HTTP or
/// EF Core. The authorization handler uses the same rules.
/// </summary>
public static class PermissionEvaluator
{
    public static bool HasPermission(IEnumerable<string> granted, string required)
    {
        ArgumentNullException.ThrowIfNull(granted);
        ArgumentException.ThrowIfNullOrWhiteSpace(required);

        return granted.Any(permission =>
            string.Equals(permission, required, StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasAllPermissions(IEnumerable<string> granted, IEnumerable<string> required)
    {
        var grantedSet = granted as IReadOnlyCollection<string> ?? granted.ToList();
        return required.All(permission => HasPermission(grantedSet, permission));
    }
}

/// <summary>
/// Ticket visibility rules: internal comments are agent-only, a closed or cancelled
/// ticket is read-only, and requesters only see the tickets they raised.
/// </summary>
public static class TicketAccessPolicy
{
    /// <summary>
    /// Permissions that mark a caller as an agent rather than a requester. Holding any of
    /// them grants organisation-wide ticket visibility; everyone else is scoped to the
    /// tickets they raised themselves.
    /// </summary>
    public static readonly IReadOnlyList<string> AgentPermissions =
    [
        Permissions.TicketsAssign,
        Permissions.TicketsManage,
        Permissions.TicketsUpdate,
        Permissions.ReportsRead
    ];

    public static bool CanViewInternalComments(IReadOnlyCollection<string> permissions)
        => PermissionEvaluator.HasPermission(permissions, Permissions.TicketsCommentInternal);

    /// <summary>
    /// True when the caller may read every ticket in the organisation. Requesters - who can
    /// raise, read and comment but not assign or update - are limited to their own tickets.
    /// </summary>
    public static bool CanReadAllTickets(IReadOnlyCollection<string> permissions)
        => AgentPermissions.Any(permission => PermissionEvaluator.HasPermission(permissions, permission));

    /// <summary>
    /// True when the caller may raise or read a ticket on behalf of somebody else.
    /// </summary>
    public static bool CanActForOtherRequesters(IReadOnlyCollection<string> permissions)
        => CanReadAllTickets(permissions);

    /// <summary>
    /// Resolves the requester filter a query must use: <c>null</c> means "no restriction",
    /// otherwise only tickets raised by the returned id are visible.
    /// </summary>
    public static Guid? VisibleRequesterScope(IReadOnlyCollection<string> permissions, Guid callerId)
        => CanReadAllTickets(permissions) ? null : callerId;

    /// <summary>
    /// Guards a specific ticket against the caller's visibility scope. Returns false when a
    /// requester is asking for a ticket somebody else raised.
    /// </summary>
    public static bool CanReadTicket(IReadOnlyCollection<string> permissions, Guid callerId, Guid requesterId)
        => CanReadAllTickets(permissions) || requesterId == callerId;

    public static bool CanCreateInternalComment(bool isInternal, IReadOnlyCollection<string> permissions)
        => !isInternal || CanViewInternalComments(permissions);

    public static bool CanModifyTicket(Domain.Tickets.TicketStatus status)
        => status is not (Domain.Tickets.TicketStatus.Closed or Domain.Tickets.TicketStatus.Cancelled);
}
