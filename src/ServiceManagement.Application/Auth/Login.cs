using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Auditing;
using ServiceManagement.Application.Common.Exceptions;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Application.Common.Security;
using ServiceManagement.Domain.Auditing;
using ServiceManagement.Domain.Identity;

namespace ServiceManagement.Application.Auth;

/// <summary>Exchanges e-mail and password for an access/refresh token pair.</summary>
public sealed record LoginCommand(string Email, string Password) : IRequest<AuthTokenDto>;

public sealed class LoginCommandValidator : AbstractValidator<LoginCommand>
{
    public LoginCommandValidator()
    {
        RuleFor(command => command.Email)
            .NotEmpty().WithMessage("Email is required.")
            .EmailAddress().WithMessage("Email must be a valid e-mail address.");

        RuleFor(command => command.Password)
            .NotEmpty().WithMessage("Password is required.");
    }
}

public sealed class LoginCommandHandler : IRequestHandler<LoginCommand, AuthTokenDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IAuditService _auditService;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTimeProvider _clock;
    private readonly AuthOptions _authOptions;
    private readonly Microsoft.Extensions.Logging.ILogger<LoginCommandHandler> _logger;

    public LoginCommandHandler(
        IApplicationDbContext dbContext,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtTokenService,
        IAuditService auditService,
        ICurrentUserService currentUser,
        IDateTimeProvider clock,
        IOptions<AuthOptions> authOptions,
        Microsoft.Extensions.Logging.ILogger<LoginCommandHandler> logger)
    {
        _dbContext = dbContext;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _auditService = auditService;
        _currentUser = currentUser;
        _clock = clock;
        _authOptions = authOptions.Value;
        _logger = logger;
    }

    public async Task<AuthTokenDto> Handle(LoginCommand request, CancellationToken cancellationToken)
    {
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var now = _clock.UtcNow;

        var user = await _dbContext.Users
            .FirstOrDefaultAsync(candidate => candidate.Email == normalizedEmail, cancellationToken);

        // An account inside its lockout window is refused before the password is even
        // checked. The message and status match a wrong password, so a locked account is
        // not distinguishable from a nonexistent one (account enumeration).
        if (user is not null && user.IsLockedOut(now))
        {
            await _auditService.RecordAsync(
                new AuditEntry(
                    AuditActions.LoginBlocked,
                    nameof(User),
                    user.Id.ToString(),
                    user.Id,
                    _currentUser.IpAddress,
                    _currentUser.CorrelationId,
                    NewValues: AuditJson.Serialize(new { user.LockoutEndsAt })),
                cancellationToken);

            throw new UnauthorizedException("Invalid e-mail or password.");
        }

        // The same generic message is used for unknown users and bad passwords so
        // the endpoint cannot be used to enumerate accounts.
        if (user is null || !_passwordHasher.Verify(user.PasswordHash, request.Password))
        {
            // TEMPORARY DIAGNOSTIC: distinguishes "no such account" from "wrong password"
            // without revealing the password or the hash. Remove once the database tests
            // are green.
            _logger.LogWarning(
                "Login diagnostic: user={UserFound} hashLength={HashLength} verify={Verified} "
                + "passwordLength={PasswordLength} passwordTrimmedSame={Trimmed}",
                user is not null,
                user?.PasswordHash.Length ?? 0,
                user is not null && _passwordHasher.Verify(user.PasswordHash, request.Password),
                request.Password?.Length ?? 0,
                request.Password == request.Password?.Trim());

            await HandleFailedLoginAsync(user, normalizedEmail, now, cancellationToken);

            throw new UnauthorizedException("Invalid e-mail or password.");
        }

        user.EnsureActive();

        // A successful sign-in clears an elapsed lockout along with its counter.
        if (user.LockoutEndsAt is not null || user.FailedLoginCount > 0)
        {
            user.ClearLockout();
        }

        var securityProfile = await UserSecurityQueryService.LoadAsync(_dbContext, user.Id, cancellationToken);

        var accessToken = _jwtTokenService.CreateAccessToken(user, securityProfile.Roles, securityProfile.Permissions);
        var refreshTokenValue = _jwtTokenService.CreateRefreshToken();
        var refreshTokenExpiresAt = now.AddDays(_authOptions.RefreshTokenDays);

        // Keep the number of live sessions bounded. Auth:MaxRefreshTokensPerUser was
        // configured but never enforced, so every login (and every rotation) left another
        // usable token behind and old sessions stayed valid until they expired.
        await EnforceSessionLimitAsync(user.Id, now, cancellationToken);

        _dbContext.RefreshTokens.Add(new RefreshToken(
            user.Id,
            _jwtTokenService.HashRefreshToken(refreshTokenValue),
            now,
            refreshTokenExpiresAt,
            _currentUser.IpAddress));

        user.RecordLogin(now);
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.RecordAsync(
            new AuditEntry(
                AuditActions.Login,
                nameof(User),
                user.Id.ToString(),
                user.Id,
                _currentUser.IpAddress,
                _currentUser.CorrelationId),
            cancellationToken);

        return new AuthTokenDto(
            accessToken.Token,
            accessToken.ExpiresAt,
            refreshTokenValue,
            refreshTokenExpiresAt,
            new UserSessionDto(
                user.Id,
                user.Email,
                user.UserName,
                user.FullName,
                securityProfile.Roles,
                securityProfile.Permissions));
    }

    /// <summary>
    /// Counts a failed sign-in for a known account and audits it. An unknown e-mail never
    /// creates state: there is no row to increment, and doing so would be an enumeration
    /// oracle. The account is locked once <c>Auth:MaxFailedLoginAttempts</c> consecutive
    /// failures are reached; <c>Auth:LockoutMinutes</c> controls the duration.
    /// </summary>
    private async Task HandleFailedLoginAsync(
        User? user,
        string normalizedEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string action = AuditActions.LoginFailed;
        DateTimeOffset? lockedUntil = null;

        if (user is not null && _authOptions.MaxFailedLoginAttempts > 0)
        {
            lockedUntil = user.RegisterFailedLogin(
                now,
                _authOptions.MaxFailedLoginAttempts,
                TimeSpan.FromMinutes(Math.Max(1, _authOptions.LockoutMinutes)));

            if (lockedUntil is not null)
            {
                action = AuditActions.AccountLockedOut;
            }
        }

        await _auditService.RecordAsync(
            new AuditEntry(
                action,
                nameof(User),
                user?.Id.ToString() ?? normalizedEmail,
                user?.Id,
                _currentUser.IpAddress,
                _currentUser.CorrelationId,
                NewValues: lockedUntil is null
                    ? null
                    : AuditJson.Serialize(new { LockoutEndsAt = lockedUntil })),
            cancellationToken);
    }

    /// <summary>
    /// Revokes the oldest active refresh tokens once the configured per-user cap would be
    /// exceeded. Nothing is deleted: the rows are kept, revoked, so the session history
    /// stays auditable and reuse detection still recognises a stale token.
    /// </summary>
    private async Task EnforceSessionLimitAsync(
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, _authOptions.MaxRefreshTokensPerUser);

        // One spare slot is left for the token this login is about to add.
        var surplus = await _dbContext.RefreshTokens
            .Where(token => token.UserId == userId && token.RevokedAt == null && token.ExpiresAt > now)
            .OrderByDescending(token => token.CreatedAt)
            .Skip(limit - 1)
            .ToListAsync(cancellationToken);

        foreach (var token in surplus)
        {
            token.Revoke(now, _currentUser.IpAddress, "SessionLimitExceeded");
        }
    }
}
