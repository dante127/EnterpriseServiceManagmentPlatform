using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Options;
using ServiceManagement.Infrastructure.Caching;
using Xunit;

namespace ServiceManagement.UnitTests.Caching;

/// <summary>
/// The cache is read on the hottest paths (catalog lookups, the dashboard aggregate), so
/// the property that matters is the stampede behaviour: when the entry is missing, how
/// many callers run the expensive factory?
///
/// Before coalescing, every concurrent caller did. These tests pin the fix using an
/// in-memory <see cref="IDistributedCache"/>, so no Redis is needed.
/// </summary>
public class DistributedCacheServiceTests
{
    private static readonly string[] CachedValue = ["a", "b"];
    private static readonly string[] UnusedValue = ["wrong"];

    [Fact]
    public async Task Concurrent_misses_run_the_factory_once()
    {
        var service = CreateService();
        var invocations = 0;
        var release = new TaskCompletionSource();

        Task<int> Factory(CancellationToken _)
        {
            Interlocked.Increment(ref invocations);
            return WaitThenReturnAsync(release.Task);
        }

        // Ten callers hit the same cold key at once.
        var callers = Enumerable.Range(0, 10)
            .Select(_ => service.GetOrCreateAsync("dashboard:1", Factory))
            .ToArray();

        // Let them all reach the gate before the leader finishes.
        await Task.Delay(100);
        release.SetResult();

        var results = await Task.WhenAll(callers);

        invocations.Should().Be(1, "only the leader should build the value");
        results.Should().OnlyContain(value => value == 42);
    }

    [Fact]
    public async Task A_cached_value_does_not_invoke_the_factory_at_all()
    {
        var service = CreateService();
        var invocations = 0;

        await service.SetAsync("catalog:1", CachedValue);

        var result = await service.GetOrCreateAsync(
            "catalog:1",
            _ =>
            {
                Interlocked.Increment(ref invocations);
                return Task.FromResult(UnusedValue);
            });

        invocations.Should().Be(0);
        result.Should().BeEquivalentTo(CachedValue);
    }

    [Fact]
    public async Task Distinct_keys_are_not_serialised_against_each_other()
    {
        var service = CreateService();
        var firstGate = new TaskCompletionSource();

        // A slow first key must not block a completely unrelated second key.
        var first = service.GetOrCreateAsync("key-a", _ => WaitThenReturnAsync(firstGate.Task));

        await Task.Delay(50);

        var second = await service.GetOrCreateAsync("key-b", _ => Task.FromResult(7))
            .WaitAsync(TimeSpan.FromSeconds(5));

        second.Should().Be(7);

        firstGate.SetResult();
        (await first).Should().Be(42);
    }

    [Fact]
    public async Task A_failing_factory_does_not_wedge_the_key()
    {
        var service = CreateService();
        var attempts = 0;

        Task<int> Failing(CancellationToken _)
        {
            attempts++;

            // First call throws, second succeeds.
            return attempts == 1
                ? Task.FromException<int>(new InvalidOperationException("boom"))
                : Task.FromResult(11);
        }

        var act = () => service.GetOrCreateAsync("flaky", Failing);

        await act.Should().ThrowAsync<InvalidOperationException>();

        // The gate must have been released, so the key is usable again.
        var recovered = await service.GetOrCreateAsync("flaky", Failing).WaitAsync(TimeSpan.FromSeconds(5));

        recovered.Should().Be(11);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_disabled_cache_still_serves_the_value()
    {
        // Redis:Enabled=false must degrade to "call the factory", never to an exception.
        var service = CreateService(enabled: false);

        var result = await service.GetOrCreateAsync("anything", _ => Task.FromResult("fresh"));

        result.Should().Be("fresh");
    }

    private static async Task<int> WaitThenReturnAsync(Task gate)
    {
        await gate;
        return 42;
    }

    private static DistributedCacheService CreateService(bool enabled = true)
        => new(
            new InMemoryDistributedCache(),
            Options.Create(new RedisOptions { Enabled = enabled, DefaultTtlMinutes = 5 }),
            NullLogger<DistributedCacheService>.Instance);

    /// <summary>Minimal in-memory <see cref="IDistributedCache"/>; no expiry needed here.</summary>
    private sealed class InMemoryDistributedCache : IDistributedCache
    {
        private readonly ConcurrentDictionary<string, byte[]> _entries = new();

        public byte[]? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
            => Task.FromResult(Get(key));

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
            => _entries[key] = value;

        public Task SetAsync(
            string key,
            byte[] value,
            DistributedCacheEntryOptions options,
            CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => _entries.TryRemove(key, out _);

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }
}
