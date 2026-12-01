using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ServiceManagement.Application.Common.Exceptions;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Domain.Identity;

namespace ServiceManagement.Application.Users;

/// <summary>Activates or deactivates an account. Deactivation rotates the security stamp.</summary>
public sealed record SetUserActivationCommand(Guid UserId, bool IsActive) : IRequest<Unit>;

public sealed class SetUserActivationCommandValidator : AbstractValidator<SetUserActivationCommand>
{
    public SetUserActivationCommandValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();
    }
}

public sealed class SetUserActivationCommandHandler : IRequestHandler<SetUserActivationCommand, Unit>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly ICacheService _cache;
    private readonly IDateTimeProvider _clock;

    public SetUserActivationCommandHandler(
        IApplicationDbContext dbContext,
        IAuditService auditService,
        ICurrentUserService currentUser,
        ICacheService cache,
        IDateTimeProvider clock)
    {
        _dbContext = dbContext;
        _auditService = auditService;
        _currentUser = currentUser;
        _cache = cache;
        _clock = clock;
    }

    public async Task<Unit> Handle(SetUserActivationCommand request, CancellationToken cancellationToken)
    {
        var user = await _dbContext.Users
            .FirstOrDefaultAsync(candidate => candidate.Id == request.UserId, cancellationToken)
            ?? throw new NotFoundException(nameof(User), request.UserId);

        if (request.IsActive)
        {
            user.Activate();
        }
        else
        {
            if (user.Id == _currentUser.UserId)
            {
                throw new ConflictException("You cannot deactivate your own account.");
            }

            user.Deactivate();

            // A deactivated account must not keep working sessions.
            var activeTokens = await _dbContext.RefreshTokens
                .Where(token => token.UserId == user.Id && token.RevokedAt == null)
                .ToListAsync(cancellationToken);

            foreach (var token in activeTokens)
            {
                token.Revoke(_clock.UtcNow, _currentUser.IpAddress, "AccountDeactivated");
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        // The stamp changed on deactivation (and reactivation must not inherit a stale
        // "inactive" answer), so the cached token check has to be evicted.
        await _cache.RemoveAsync(Common.Caching.CacheKeys.SecurityStamp(user.Id), cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                request.IsActive ? AuditActions.UserActivated : AuditActions.UserDeactivated,
                nameof(User),
                user.Id.ToString(),
                _currentUser.UserId,
                _currentUser.IpAddress,
                _currentUser.CorrelationId),
            cancellationToken);

        return Unit.Value;
    }
}

/// <summary>Replaces the role set of a user.</summary>
public sealed record AssignUserRolesCommand(Guid UserId, IReadOnlyList<string> Roles) : IRequest<Unit>;

public sealed class AssignUserRolesCommandValidator : AbstractValidator<AssignUserRolesCommand>
{
    public AssignUserRolesCommandValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();
        RuleFor(command => command.Roles).NotEmpty().WithMessage("At least one role must be assigned.");
    }
}

public sealed class AssignUserRolesCommandHandler : IRequestHandler<AssignUserRolesCommand, Unit>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly ICacheService _cache;

    public AssignUserRolesCommandHandler(
        IApplicationDbContext dbContext,
        IAuditService auditService,
        ICurrentUserService currentUser,
        ICacheService cache)
    {
        _dbContext = dbContext;
        _auditService = auditService;
        _currentUser = currentUser;
        _cache = cache;
    }

    public async Task<Unit> Handle(AssignUserRolesCommand request, CancellationToken cancellationToken)
    {
        var user = await _dbContext.Users
            .Include(candidate => candidate.UserRoles)
            .FirstOrDefaultAsync(candidate => candidate.Id == request.UserId, cancellationToken)
            ?? throw new NotFoundException(nameof(User), request.UserId);

        var requested = request.Roles
            .Select(role => role.Trim())
            .Where(role => role.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var roles = await _dbContext.Roles
            .Where(role => requested.Contains(role.Name))
            .ToListAsync(cancellationToken);

        if (roles.Count != requested.Count)
        {
            var unknown = requested
                .Where(name => roles.All(role => !string.Equals(role.Name, name, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            throw new NotFoundException($"Unknown role(s): {string.Join(", ", unknown)}.");
        }

        var previousRoles = await _dbContext.UserRoles
            .AsNoTracking()
            .Where(userRole => userRole.UserId == user.Id)
            .Select(userRole => userRole.Role.Name)
            .ToListAsync(cancellationToken);

        // Which grants already existed decides which ones are new below.
        var existingRoleIds = user.UserRoles.Select(userRole => userRole.RoleId).ToHashSet();

        foreach (var existing in user.UserRoles.ToList())
        {
            user.RemoveRole(existing.RoleId);
        }

        foreach (var role in roles)
        {
            user.AddRole(role.Id);
        }

        // Added explicitly: the user is already tracked, so a grant that exists only in its
        // backing collection is picked up by DetectChanges, and a detected entity with a
        // populated key is assumed to be an existing row whatever its real state. These get
        // their key in the constructor, so the result was an UPDATE for a row that had never
        // been inserted; it matched nothing and failed as a concurrency error.
        _dbContext.UserRoles.AddRange(
            user.UserRoles.Where(userRole => !existingRoleIds.Contains(userRole.RoleId)));

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Permission lookups are cached, so the cache must be invalidated.
        await _cache.RemoveAsync(Common.Caching.CacheKeys.UserPermissions(user.Id), cancellationToken);
        await _cache.RemoveAsync(Common.Caching.CacheKeys.UserRoles(user.Id), cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.UserRoleChanged,
                nameof(User),
                user.Id.ToString(),
                _currentUser.UserId,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                Common.Auditing.AuditJson.Serialize(new { Roles = previousRoles }),
                Common.Auditing.AuditJson.Serialize(new { Roles = roles.Select(role => role.Name) })),
            cancellationToken);

        return Unit.Value;
    }
}
