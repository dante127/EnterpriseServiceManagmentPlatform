using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Auditing;
using ServiceManagement.Application.Common.Exceptions;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Domain.Notifications;
using ServiceManagement.Domain.Organizations;
using ServiceManagement.Domain.ServiceCatalog;
using ServiceManagement.Domain.Tickets;

namespace ServiceManagement.Application.Tickets;

/// <summary>Updates ticket details and (optionally) its priority, recalculating SLA targets.</summary>
public sealed record UpdateTicketCommand(
    Guid TicketId,
    string Title,
    string Description,
    Guid CategoryId,
    Guid? PriorityId,
    string? RowVersion) : IRequest<TicketDetailDto>;

public sealed class UpdateTicketCommandValidator : AbstractValidator<UpdateTicketCommand>
{
    public UpdateTicketCommandValidator()
    {
        RuleFor(command => command.TicketId).NotEmpty();
        RuleFor(command => command.Title).NotEmpty().MaximumLength(300);
        RuleFor(command => command.Description).NotEmpty().MaximumLength(8000);
        RuleFor(command => command.CategoryId).NotEmpty();
    }
}

public sealed class UpdateTicketCommandHandler : IRequestHandler<UpdateTicketCommand, TicketDetailDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTimeProvider _clock;
    private readonly SlaOptions _slaOptions;

    public UpdateTicketCommandHandler(
        IApplicationDbContext dbContext,
        IAuditService auditService,
        ICurrentUserService currentUser,
        IDateTimeProvider clock,
        IOptions<SlaOptions> slaOptions)
    {
        _dbContext = dbContext;
        _auditService = auditService;
        _currentUser = currentUser;
        _clock = clock;
        _slaOptions = slaOptions.Value;
    }

    public async Task<TicketDetailDto> Handle(UpdateTicketCommand request, CancellationToken cancellationToken)
    {
        var ticket = await _dbContext.Tickets
            .Include(candidate => candidate.Service)
            .FirstOrDefaultAsync(candidate => candidate.Id == request.TicketId, cancellationToken)
            ?? throw new NotFoundException(nameof(Ticket), request.TicketId);

        TicketConcurrency.EnsureUnchanged(ticket, request.RowVersion);

        var previous = new { ticket.Title, ticket.Description, ticket.CategoryId, ticket.PriorityId };

        var priorityChanged = ticket.UpdateDetails(
            request.Title,
            request.Description,
            request.CategoryId,
            request.PriorityId ?? ticket.PriorityId);

        if (priorityChanged)
        {
            await RecalculateSlaAsync(ticket, cancellationToken);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.TicketUpdated,
                nameof(Ticket),
                ticket.Id.ToString(),
                _currentUser.UserId,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                AuditJson.Serialize(previous),
                AuditJson.Serialize(new { ticket.Title, ticket.Description, ticket.CategoryId, ticket.PriorityId })),
            cancellationToken);

        return await TicketQueries.LoadDetailAsync(_dbContext, ticket.Id, cancellationToken);
    }

    /// <summary>
    /// Re-derives the deadlines after a priority change, using the same precedence as
    /// ticket creation: the service default policy, then an active policy for the new
    /// priority, then the configured fallback targets. The fallback matters - without it
    /// a priority without a policy would leave the ticket with no deadlines and it would
    /// silently stop being monitored.
    /// </summary>
    private async Task RecalculateSlaAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        SlaPolicy? policy = null;

        if (ticket.Service.DefaultSlaPolicyId is not null)
        {
            policy = await _dbContext.SlaPolicies
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    candidate => candidate.Id == ticket.Service.DefaultSlaPolicyId && candidate.IsActive,
                    cancellationToken);
        }

        policy ??= await _dbContext.SlaPolicies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.PriorityId == ticket.PriorityId && candidate.IsActive,
                cancellationToken);

        var now = _clock.UtcNow;

        if (policy is not null)
        {
            ticket.ApplySlaPolicy(
                policy.FirstResponseMinutes,
                policy.ResolutionMinutes,
                policy.AtRiskThresholdPercent,
                now);
            return;
        }

        ticket.ApplySlaPolicy(
            _slaOptions.FallbackFirstResponseMinutes,
            _slaOptions.FallbackResolutionMinutes,
            _slaOptions.AtRiskThresholdPercent,
            now);
    }
}

/// <summary>Assigns or reassigns a ticket to a user and/or a team.</summary>
public sealed record AssignTicketCommand(
    Guid TicketId,
    Guid? AssigneeId,
    Guid? TeamId,
    string? Reason,
    string? RowVersion) : IRequest<TicketDetailDto>;

public sealed class AssignTicketCommandValidator : AbstractValidator<AssignTicketCommand>
{
    public AssignTicketCommandValidator()
    {
        RuleFor(command => command.TicketId).NotEmpty();

        RuleFor(command => command)
            .Must(command => command.AssigneeId is not null || command.TeamId is not null)
            .WithMessage("Either an assignee or a team must be supplied.");

        RuleFor(command => command.Reason).MaximumLength(500);
    }
}

public sealed class AssignTicketCommandHandler : IRequestHandler<AssignTicketCommand, TicketDetailDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly INotificationService _notificationService;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTimeProvider _clock;

    public AssignTicketCommandHandler(
        IApplicationDbContext dbContext,
        INotificationService notificationService,
        IAuditService auditService,
        ICurrentUserService currentUser,
        IDateTimeProvider clock)
    {
        _dbContext = dbContext;
        _notificationService = notificationService;
        _auditService = auditService;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<TicketDetailDto> Handle(AssignTicketCommand request, CancellationToken cancellationToken)
    {
        var ticket = await _dbContext.Tickets
            .FirstOrDefaultAsync(candidate => candidate.Id == request.TicketId, cancellationToken)
            ?? throw new NotFoundException(nameof(Ticket), request.TicketId);

        TicketConcurrency.EnsureUnchanged(ticket, request.RowVersion);

        var changedBy = _currentUser.RequireUserId();
        var now = _clock.UtcNow;

        var wasAssigned = ticket.AssignedToId is not null || ticket.AssignedTeamId is not null;
        var previousAssigneeId = ticket.AssignedToId;
        var historyBefore = ticket.AssignmentHistory.Count;

        if (request.AssigneeId is not null)
        {
            var assigneeExists = await _dbContext.Users
                .AnyAsync(user => user.Id == request.AssigneeId && user.IsActive, cancellationToken);

            if (!assigneeExists)
            {
                throw new NotFoundException("User", request.AssigneeId);
            }

            ticket.AssignToUser(request.AssigneeId.Value, changedBy, request.Reason, now);
        }

        if (request.TeamId is not null)
        {
            var teamExists = await _dbContext.Teams
                .AnyAsync(team => team.Id == request.TeamId, cancellationToken);

            if (!teamExists)
            {
                throw new NotFoundException(nameof(Team), request.TeamId);
            }

            ticket.AssignToTeam(request.TeamId.Value, changedBy, request.Reason, now);
        }

        // History rows are appended to a backing collection on a ticket that EF is already
        // tracking. DetectChanges then treats each one as an existing row - it is constructed
        // with its key populated - and issues an UPDATE that matches nothing, which surfaces
        // as a concurrency error on the ticket itself. Adding them explicitly states that they
        // are new. Taken as a slice rather than Last(), because an assignment can record more
        // than one row.
        _dbContext.TicketAssignmentHistories.AddRange(
            ticket.AssignmentHistory.Skip(historyBefore));

        var notificationType = wasAssigned
            ? NotificationType.TicketReassigned
            : NotificationType.TicketAssigned;

        var recipients = new List<Guid>();

        if (ticket.AssignedToId is not null)
        {
            recipients.Add(ticket.AssignedToId.Value);
        }
        else if (ticket.AssignedTeamId is not null)
        {
            var memberIds = await _dbContext.TeamMembers
                .AsNoTracking()
                .Where(member => member.TeamId == ticket.AssignedTeamId)
                .Select(member => member.UserId)
                .ToListAsync(cancellationToken);

            recipients.AddRange(memberIds);
        }

        var targets = recipients
            .Where(userId => userId != changedBy)
            .Distinct()
            .ToList();

        await _notificationService.NotifyManyAsync(
            targets.Select(userId => new NotificationMessage(
                userId,
                notificationType,
                notificationType == NotificationType.TicketReassigned ? "Ticket reassigned" : "Ticket assigned",
                $"Ticket {ticket.TicketNumber} '{ticket.Title}' was "
                    + (notificationType == NotificationType.TicketReassigned ? "reassigned" : "assigned")
                    + " to you.",
                nameof(Ticket),
                ticket.Id.ToString(),
                _currentUser.CorrelationId)),
            cancellationToken);

        // One commit covers the assignment and the queued notifications, so the
        // notification cannot be lost if the process dies here.
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.TicketAssigned,
                nameof(Ticket),
                ticket.Id.ToString(),
                changedBy,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                AuditJson.Serialize(new { AssignedToId = previousAssigneeId }),
                AuditJson.Serialize(new { ticket.AssignedToId, ticket.AssignedTeamId, request.Reason })),
            cancellationToken);

        return await TicketQueries.LoadDetailAsync(_dbContext, ticket.Id, cancellationToken);
    }
}

/// <summary>Moves a ticket through the controlled status workflow.</summary>
public sealed record ChangeTicketStatusCommand(
    Guid TicketId,
    TicketStatus Status,
    string? RowVersion) : IRequest<TicketDetailDto>;

public sealed class ChangeTicketStatusCommandValidator : AbstractValidator<ChangeTicketStatusCommand>
{
    public ChangeTicketStatusCommandValidator()
    {
        RuleFor(command => command.TicketId).NotEmpty();
        RuleFor(command => command.Status).IsInEnum();
    }
}

public sealed class ChangeTicketStatusCommandHandler : IRequestHandler<ChangeTicketStatusCommand, TicketDetailDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly INotificationService _notificationService;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTimeProvider _clock;

    public ChangeTicketStatusCommandHandler(
        IApplicationDbContext dbContext,
        INotificationService notificationService,
        IAuditService auditService,
        ICurrentUserService currentUser,
        IDateTimeProvider clock)
    {
        _dbContext = dbContext;
        _notificationService = notificationService;
        _auditService = auditService;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<TicketDetailDto> Handle(
        ChangeTicketStatusCommand request,
        CancellationToken cancellationToken)
    {
        var ticket = await _dbContext.Tickets
            .FirstOrDefaultAsync(candidate => candidate.Id == request.TicketId, cancellationToken)
            ?? throw new NotFoundException(nameof(Ticket), request.TicketId);

        TicketConcurrency.EnsureUnchanged(ticket, request.RowVersion);

        var changedBy = _currentUser.RequireUserId();
        var previousStatus = ticket.Status;

        ticket.ChangeStatus(request.Status, changedBy, _clock.UtcNow);

        var recipients = new[] { ticket.RequesterId, ticket.AssignedToId ?? Guid.Empty }
            .Where(userId => userId != Guid.Empty && userId != changedBy)
            .Distinct()
            .ToList();

        await _notificationService.NotifyManyAsync(
            recipients.Select(userId => new NotificationMessage(
                userId,
                NotificationType.TicketStatusChanged,
                "Ticket status changed",
                $"Ticket {ticket.TicketNumber} moved from {previousStatus} to {ticket.Status}.",
                nameof(Ticket),
                ticket.Id.ToString(),
                _currentUser.CorrelationId)),
            cancellationToken);

        // The status change and the queued notifications commit together.
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.TicketStatusChanged,
                nameof(Ticket),
                ticket.Id.ToString(),
                changedBy,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                AuditJson.Serialize(new { Status = previousStatus.ToString() }),
                AuditJson.Serialize(new { Status = ticket.Status.ToString() })),
            cancellationToken);

        return await TicketQueries.LoadDetailAsync(_dbContext, ticket.Id, cancellationToken);
    }
}

/// <summary>Soft-deletes a ticket. The row is retained for auditing.</summary>
public sealed record DeleteTicketCommand(Guid TicketId) : IRequest<Unit>;

public sealed class DeleteTicketCommandValidator : AbstractValidator<DeleteTicketCommand>
{
    public DeleteTicketCommandValidator()
    {
        RuleFor(command => command.TicketId).NotEmpty();
    }
}

public sealed class DeleteTicketCommandHandler : IRequestHandler<DeleteTicketCommand, Unit>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTimeProvider _clock;

    public DeleteTicketCommandHandler(
        IApplicationDbContext dbContext,
        IAuditService auditService,
        ICurrentUserService currentUser,
        IDateTimeProvider clock)
    {
        _dbContext = dbContext;
        _auditService = auditService;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<Unit> Handle(DeleteTicketCommand request, CancellationToken cancellationToken)
    {
        var ticket = await _dbContext.Tickets
            .FirstOrDefaultAsync(candidate => candidate.Id == request.TicketId, cancellationToken)
            ?? throw new NotFoundException(nameof(Ticket), request.TicketId);

        ticket.IsDeleted = true;
        ticket.DeletedAt = _clock.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.TicketDeleted,
                nameof(Ticket),
                ticket.Id.ToString(),
                _currentUser.UserId,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                AuditJson.Serialize(new { ticket.TicketNumber, ticket.Title, Status = ticket.Status.ToString() })),
            cancellationToken);

        return Unit.Value;
    }
}
