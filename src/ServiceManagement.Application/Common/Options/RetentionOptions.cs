namespace ServiceManagement.Application.Common.Options;

/// <summary>
/// Retention for the append-only tables the platform writes on every request.
///
/// These settings delete data, so they are named and documented as such rather than
/// hidden among the cache tuning knobs. Every value is in days; <c>0</c> means "keep
/// forever", which is the only way to switch the behaviour off.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    /// <summary>
    /// How long audit records are kept. <c>0</c> keeps them forever.
    ///
    /// This is the one setting that destroys security-relevant history, so it defaults to
    /// a year rather than to "off": an unbounded `AuditLogs` table is a real operational
    /// problem, but so is silently discarding evidence. <see cref="MinimumAuditLogDays"/>
    /// enforces a floor, and every purge is logged as a warning with the count and cutoff
    /// so it can never happen invisibly.
    /// </summary>
    public int AuditLogDays { get; set; } = 365;

    /// <summary>
    /// A floor that configuration cannot go below, so a mistyped environment variable
    /// cannot wipe the audit trail. One month.
    /// </summary>
    public const int MinimumAuditLogDays = 30;

    /// <summary>
    /// How long delivered outbox messages are kept before being purged. Processed rows
    /// exist only to prove a notification was delivered, so they can be removed once the
    /// inbox row is safely committed. <c>0</c> keeps them forever.
    /// </summary>
    public int ProcessedOutboxDays { get; set; } = 7;

    /// <summary>The audit retention actually applied, with the floor enforced.</summary>
    public int EffectiveAuditLogDays =>
        AuditLogDays <= 0 ? 0 : Math.Max(MinimumAuditLogDays, AuditLogDays);
}
