namespace ServiceManagement.Application.Common.Interfaces;

/// <summary>
/// Decides whether an access token may still be accepted. A token is only as good as
/// the account's current security stamp: rotating the stamp (password change,
/// deactivation, administrative sign-out) must invalidate tokens issued before it,
/// rather than letting them run until they expire on their own.
/// </summary>
public interface ISecurityStampValidator
{
    /// <summary>
    /// Returns <c>true</c> when the stamp carried by the token matches the account's
    /// current stamp and the account is still active.
    /// </summary>
    Task<bool> IsTokenStillValidAsync(
        Guid userId,
        string? tokenSecurityStamp,
        CancellationToken cancellationToken = default);
}
