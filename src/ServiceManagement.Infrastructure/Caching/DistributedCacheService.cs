using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceManagement.Application.Common.Interfaces;
using ServiceManagement.Application.Common.Options;

namespace ServiceManagement.Infrastructure.Caching;

/// <summary>
/// Cache-aside wrapper over <see cref="IDistributedCache"/>. Every operation is
/// best-effort: if Redis is unavailable the API keeps working (slower), because
/// a cache outage must never take tickets down.
/// </summary>
public sealed class DistributedCacheService : ICacheService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// One gate per cache key, so concurrent misses for the same key produce one factory
    /// call instead of one per caller.
    ///
    /// Without this, a cold cache or a TTL expiring under load let every in-flight request
    /// run the same expensive query at once - the classic stampede. The gates are
    /// per-process, which is the honest boundary: replicas still stampede against each
    /// other, and fixing that properly needs a distributed lock or request coalescing at
    /// the ingress.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> KeyGates = new(StringComparer.Ordinal);

    private readonly IDistributedCache _cache;
    private readonly RedisOptions _options;
    private readonly ILogger<DistributedCacheService> _logger;

    public DistributedCacheService(
        IDistributedCache cache,
        IOptions<RedisOptions> options,
        ILogger<DistributedCacheService> logger)
    {
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return default;
        }

        try
        {
            var payload = await _cache.GetAsync(key, cancellationToken);

            return payload is null or { Length: 0 }
                ? default
                : JsonSerializer.Deserialize<T>(payload, SerializerOptions);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cache read failed for {CacheKey}; serving from source.", key);
            return default;
        }
    }

    /// <summary>
    /// Reads a key and reports whether it was there, which <see cref="GetAsync{T}"/> cannot
    /// do: it returns <c>default</c> for a miss, and for a value type that is
    /// indistinguishable from a stored zero.
    /// </summary>
    private async Task<(bool Found, T? Value)> TryReadAsync<T>(
        string key,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return (false, default);
        }

        try
        {
            var payload = await _cache.GetAsync(key, cancellationToken);

            if (payload is null or { Length: 0 })
            {
                return (false, default);
            }

            return (true, JsonSerializer.Deserialize<T>(payload, SerializerOptions));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cache read failed for {CacheKey}; serving from source.", key);
            return (false, default);
        }
    }

    public async Task SetAsync<T>(
        string key,
        T value,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled || value is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(value, SerializerOptions);

            await _cache.SetAsync(
                key,
                payload,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = timeToLive
                        ?? TimeSpan.FromMinutes(Math.Max(1, _options.DefaultTtlMinutes))
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cache write failed for {CacheKey}.", key);
        }
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return;
        }

        try
        {
            await _cache.RemoveAsync(key, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cache invalidation failed for {CacheKey}.", key);
        }
    }

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);

        // Read through a method that reports *presence*, not a defaulted value. `GetAsync`
        // returns default(T) for a miss, and `default(int) is not null` is true - so testing
        // the value for null made this method return 0 for any value-type aggregate and
        // never call the factory at all.
        var (found, cached) = await TryReadAsync<T>(key, cancellationToken);

        if (found)
        {
            return cached!;
        }

        // Only the first caller for this key builds the value; the rest wait and then read
        // what it wrote. A caller that finds the cache empty again (the leader failed, or
        // the cache is disabled) simply runs the factory itself rather than failing.
        var gate = KeyGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);

        try
        {
            (found, cached) = await TryReadAsync<T>(key, cancellationToken);

            if (found)
            {
                return cached!;
            }

            var created = await factory(cancellationToken);

            await SetAsync(key, created, timeToLive, cancellationToken);

            return created;
        }
        finally
        {
            gate.Release();

            // Reclaim the gate once nobody is waiting, so a long-lived process does not
            // accumulate one semaphore per key it has ever missed on. Removing it while
            // another caller is between GetOrAdd and WaitAsync only means that caller
            // waits on its own orphaned gate: no deadlock, no missed release, and the cost
            // is a single uncoalesced factory call.
            if (gate.CurrentCount == 1)
            {
                KeyGates.TryRemove(new KeyValuePair<string, SemaphoreSlim>(key, gate));
            }
        }
    }
}
