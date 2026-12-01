using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Infrastructure.BackgroundJobs;
using ServiceManagement.Infrastructure.Persistence;
using ServiceManagement.Infrastructure.Persistence.Seed;
using ServiceManagement.Infrastructure.Security;
using ServiceManagement.IntegrationTests.Infrastructure;
using Xunit;

namespace ServiceManagement.IntegrationTests;

/// <summary>
/// The application lock is what stops two replicas running the same background cycle. It
/// is now transaction-owned, so these tests assert real <c>sp_getapplock</c> behaviour
/// against SQL Server rather than trusting the setup.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class BackgroundJobLockTests
{
    private readonly DatabaseFixture _fixture;

    public BackgroundJobLockTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Only_one_of_two_concurrent_runners_does_the_work()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        var executed = 0;
        var gate = new TaskCompletionSource();

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        // The first runner holds the lock until it is told to finish.
        var holder = DatabaseJobLock.RunExclusivelyAsync(
            firstContext,
            "test-resource",
            async _ =>
            {
                Interlocked.Increment(ref executed);
                await gate.Task;
            },
            CancellationToken.None);

        // Give the holder time to take the lock before the contender tries.
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        var contenderRan = await DatabaseJobLock.RunExclusivelyAsync(
            secondContext,
            "test-resource",
            _ =>
            {
                Interlocked.Increment(ref executed);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        gate.SetResult();
        var holderRan = await holder;

        holderRan.Should().BeTrue();
        contenderRan.Should().BeFalse("the lock is held by the first runner");
        executed.Should().Be(1);
    }

    [SkippableFact]
    public async Task The_lock_is_released_after_a_successful_cycle()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        await using var first = _fixture.CreateContext();
        await using var second = _fixture.CreateContext();

        var firstRan = await DatabaseJobLock.RunExclusivelyAsync(
            first,
            "sequential-resource",
            _ => Task.CompletedTask,
            CancellationToken.None);

        var secondRan = await DatabaseJobLock.RunExclusivelyAsync(
            second,
            "sequential-resource",
            _ => Task.CompletedTask,
            CancellationToken.None);

        firstRan.Should().BeTrue();
        secondRan.Should().BeTrue("the lock was released when the first cycle committed");
    }

    [SkippableFact]
    public async Task A_failing_cycle_still_releases_the_lock()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await _fixture.ResetAsync();

        await using (var context = _fixture.CreateContext())
        {
            await DatabaseSeeder.SeedAsync(context, new IdentityPasswordHasher(), DatabaseFixture.Clock);
        }

        await using var first = _fixture.CreateContext();
        await using var second = _fixture.CreateContext();

        var failed = async () => await DatabaseJobLock.RunExclusivelyAsync(
            first,
            "failing-resource",
            _ => throw new InvalidOperationException("cycle blew up"),
            CancellationToken.None);

        await failed.Should().ThrowAsync<InvalidOperationException>();

        // The transaction rolled back, so the lock must be gone.
        var secondRan = await DatabaseJobLock.RunExclusivelyAsync(
            second,
            "failing-resource",
            _ => Task.CompletedTask,
            CancellationToken.None);

        secondRan.Should().BeTrue();
    }
}
