namespace ServiceManagement.Application.Common.Options;

/// <summary>Strongly typed background worker configuration.</summary>
public sealed class BackgroundJobOptions
{
    public const string SectionName = "BackgroundJobs";

    public bool Enabled { get; set; } = true;

    public int SlaScanIntervalMinutes { get; set; } = 5;

    public int RefreshTokenCleanupIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// How often the notification outbox is drained. Short by default: the delay between a
    /// ticket being assigned and the assignee's inbox being populated is this interval.
    /// </summary>
    public int OutboxPollIntervalSeconds { get; set; } = 15;
}
