using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Serialization;


namespace SkyWebFramework.Caching
{
    #region Options & Enums

    /// <summary>
    /// Global cache options for EasyFramework.Caching.
    /// </summary>
    public class CacheOptions
    {
        public  TimeSpan DefaultTtl { get; set; } = TimeSpan.FromMinutes(5);
        public string KeyPrefix { get; set; } = string.Empty;
        public bool SuppressExceptions { get; set; } = false;
        public bool EnableCompression { get; set; } = false;
        public JsonSerializerType SerializerType { get; set; } = JsonSerializerType.SystemTextJson;
        public JsonSerializerOptions? JsonOptions { get; init; }
    }

    public enum JsonSerializerType
    {
        SystemTextJson,
        NewtonsoftJson
    }

    /// <summary>
    /// Per-entry cache options.
    /// </summary>
    public record CacheEntryOptions
    {
        public TimeSpan? AbsoluteExpiration { get; init; }
        public TimeSpan? SlidingExpiration { get; init; }
        public TimeSpan? AbsoluteExpirationRelativeToNow { get; init; }
        public CacheItemPriority Priority { get; init; } = CacheItemPriority.Normal;
        public long? Size { get; init; }
        public TimeSpan? AutoRefreshBeforeExpiry { get; init; }
    }

    #endregion

    #region Metrics

    public class CacheMetrics
    {
        private long _hits;
        private long _misses;
        private long _errors;

        public long Hits => Interlocked.Read(ref _hits);
        public long Misses => Interlocked.Read(ref _misses);
        public long Errors => Interlocked.Read(ref _errors);

        public void RecordHit() => Interlocked.Increment(ref _hits);
        public void RecordMiss() => Interlocked.Increment(ref _misses);
        public void RecordError() => Interlocked.Increment(ref _errors);
    }

    #endregion

    #region Interfaces

    public interface IEasyCache
    {
        Task<T?> GetAsync<T>(string key);
        Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null);
        Task<bool> RemoveAsync(string key);
        Task<bool> ExistsAsync(string key);
        Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null);
        Task<IEnumerable<string>> GetKeysAsync(string pattern = "*");
        Task ClearAsync();

        /// <summary>
        /// Return a scoped view of this cache (prefixes keys automatically).
        /// </summary>
        IEasyCache WithScope(string scopeName);

        CacheMetrics Metrics { get; }
    }

    public interface IDistributedEasyCache : IEasyCache
    {
        Task RefreshAsync(string key);
        Task<T?> GetAndRemoveAsync<T>(string key);
    }

    #endregion

    #region Memory Cache Implementation

    public class MemoryEasyCache : IEasyCache
    {
        private readonly IMemoryCache _cache;
        private readonly ILogger<MemoryEasyCache> _logger;
        private readonly CacheOptions _options;
        private readonly ConcurrentDictionary<string, byte> _keys = new();
        private readonly SemaphoreSlim _globalSemaphore = new(1, 1);
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

        public CacheMetrics Metrics { get; } = new();

        public MemoryEasyCache(IMemoryCache cache, ILogger<MemoryEasyCache> logger, CacheOptions options)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options ?? new CacheOptions();
        }

        private string Key(string key) => string.Concat(_options.KeyPrefix, key);

        public Task<T?> GetAsync<T>(string key)
        {
            try
            {
                var actual = Key(key);
                if (_cache.TryGetValue(actual, out T? value))
                {
                    Metrics.RecordHit();
                    _logger.LogDebug("Memory cache GET hit for {Key}", actual);
                    return Task.FromResult<T?>(value);
                }

                Metrics.RecordMiss();
                _logger.LogDebug("Memory cache GET miss for {Key}", actual);
                return Task.FromResult<T?>(default);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Memory cache GET error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return Task.FromResult<T?>(default);
            }
        }

        public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null)
        {
            try
            {
                if (value == null) return Task.CompletedTask;
                var actual = Key(key);
                var cacheOptions = CreateMemoryCacheEntryOptions(options ?? new CacheEntryOptions { AbsoluteExpirationRelativeToNow = _options.DefaultTtl });
                _cache.Set(actual, value, cacheOptions);
                _keys[actual] = 0;
                _logger.LogDebug("Memory cache SET for {Key}", actual);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Memory cache SET error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
            }
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string key)
        {
            try
            {
                var actual = Key(key);
                _cache.Remove(actual);
                _keys.TryRemove(actual, out _);
                _logger.LogDebug("Memory cache REMOVE for {Key}", actual);
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Memory cache REMOVE error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return Task.FromResult(false);
            }
        }

        public Task<bool> ExistsAsync(string key)
        {
            try
            {
                var actual = Key(key);
                var exists = _cache.TryGetValue(actual, out _);
                _logger.LogDebug("Memory cache EXISTS for {Key}: {Exists}", actual, exists);
                return Task.FromResult(exists);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Memory cache EXISTS error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return Task.FromResult(false);
            }
        }

        public async Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
        {
            var actual = Key(key);

            if (await ExistsAsync(key))
                return await GetAsync<T>(key);

            var sem = _locks.GetOrAdd(actual, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync();
            try
            {
                // re-check after entering lock
                if (await ExistsAsync(key))
                    return await GetAsync<T>(key);

                var value = await factory();
                if (value != null)
                    await SetAsync(key, value, options);

                return value;
            }
            finally
            {
                sem.Release();
                _locks.TryRemove(actual, out _);
            }
        }

        public Task<IEnumerable<string>> GetKeysAsync(string pattern = "*")
        {
            // very simple pattern handling: * prefix/suffix
            var keys = _keys.Keys.Select(k => k.StartsWith(_options.KeyPrefix) ? k.Substring(_options.KeyPrefix.Length) : k);
            if (pattern == "*" || string.IsNullOrEmpty(pattern))
                return Task.FromResult(keys.AsEnumerable());

            if (pattern.StartsWith("*") && pattern.EndsWith("*"))
            {
                var inner = pattern.Trim('*');
                keys = keys.Where(k => k.Contains(inner));
            }
            else if (pattern.StartsWith("*"))
            {
                var suffix = pattern.TrimStart('*');
                keys = keys.Where(k => k.EndsWith(suffix));
            }
            else if (pattern.EndsWith("*"))
            {
                var prefix = pattern.TrimEnd('*');
                keys = keys.Where(k => k.StartsWith(prefix));
            }
            else
            {
                keys = keys.Where(k => k == pattern);
            }

            return Task.FromResult(keys.AsEnumerable());
        }

        public Task ClearAsync()
        {
            try
            {
                foreach (var key in _keys.Keys)
                {
                    _cache.Remove(key);
                }
                _keys.Clear();
                _logger.LogInformation("Memory cache cleared");
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Memory cache CLEAR error");
                if (!_options.SuppressExceptions) throw;
            }

            return Task.CompletedTask;
        }

        private MemoryCacheEntryOptions CreateMemoryCacheEntryOptions(CacheEntryOptions options)
        {
            var cacheOptions = new MemoryCacheEntryOptions();

            if (options.AbsoluteExpiration.HasValue)
                cacheOptions.SetAbsoluteExpiration(options.AbsoluteExpiration.Value);

            if (options.SlidingExpiration.HasValue)
                cacheOptions.SetSlidingExpiration(options.SlidingExpiration.Value);

            if (options.AbsoluteExpirationRelativeToNow.HasValue)
                cacheOptions.SetAbsoluteExpiration(DateTimeOffset.UtcNow + options.AbsoluteExpirationRelativeToNow.Value);

            cacheOptions.SetPriority(options.Priority);

            if (options.Size.HasValue)
                cacheOptions.SetSize(options.Size.Value);

            return cacheOptions;
        }

        public IEasyCache WithScope(string scopeName) => new ScopedEasyCache(this, scopeName);

        #region Nested Scoped Cache
        private sealed class ScopedEasyCache : IEasyCache
        {
            private readonly MemoryEasyCache _parent;
            private readonly string _scopePrefix;
            public CacheMetrics Metrics => _parent.Metrics;

            public ScopedEasyCache(MemoryEasyCache parent, string scopeName)
            {
                _parent = parent;
                _scopePrefix = scopeName + ":";
            }

            private string ScopedKey(string key) => _scopePrefix + key;

            public Task<T?> GetAsync<T>(string key) => _parent.GetAsync<T>(ScopedKey(key));
            public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null) => _parent.SetAsync(ScopedKey(key), value, options);
            public Task<bool> RemoveAsync(string key) => _parent.RemoveAsync(ScopedKey(key));
            public Task<bool> ExistsAsync(string key) => _parent.ExistsAsync(ScopedKey(key));
            public Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
                => _parent.GetOrSetAsync(ScopedKey(key), () => factory(), options);
            public Task<IEnumerable<string>> GetKeysAsync(string pattern = "*") => _parent.GetKeysAsync(pattern);
            public Task ClearAsync() => _parent.ClearAsync();
            public IEasyCache WithScope(string scopeName) => _parent.WithScope(_scopePrefix + scopeName);
        }
        #endregion
    }

    #endregion

    #region Distributed Implementation

    public class DistributedEasyCache : IDistributedEasyCache
    {
        private readonly IDistributedCache _cache;
        private readonly ILogger<DistributedEasyCache> _logger;
        private readonly CacheOptions _options;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

        public CacheMetrics Metrics { get; } = new();

        public DistributedEasyCache(IDistributedCache cache, ILogger<DistributedEasyCache> logger, CacheOptions options)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options ?? new CacheOptions();
        }

        private string Key(string key) => string.Concat(_options.KeyPrefix, key);

        public async Task<T?> GetAsync<T>(string key)
        {
            try
            {
                var actual = Key(key);
                var data = await _cache.GetAsync(actual);
                if (data == null)
                {
                    Metrics.RecordMiss();
                    _logger.LogDebug("Distributed cache MISS for {Key}", actual);
                    return default;
                }

                var json = _options.EnableCompression ? DecompressToString(data) : Encoding.UTF8.GetString(data);
                var value = Deserialize<T>(json);
                Metrics.RecordHit();
                _logger.LogDebug("Distributed cache HIT for {Key}", actual);
                return value;
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Distributed cache GET error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return default;
            }
        }

        public async Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null)
        {
            try
            {              if (value == null) return;
                var actual = Key(key);
                var json = Serialize(value);
                var data = _options.EnableCompression ? Compress(Encoding.UTF8.GetBytes(json)) : Encoding.UTF8.GetBytes(json);
                var cacheOptions = CreateDistributedCacheEntryOptions(options ?? new CacheEntryOptions { AbsoluteExpirationRelativeToNow = _options.DefaultTtl });
                await _cache.SetAsync(actual, data, cacheOptions);
                _logger.LogDebug("Distributed cache SET for {Key}", actual);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Distributed cache SET error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
            }
        }

        public async Task<bool> RemoveAsync(string key)
        {
            try
            {                var actual = Key(key);
                await _cache.RemoveAsync(actual);
                _logger.LogDebug("Distributed cache REMOVE for {Key}", actual);
                return true;
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Distributed cache REMOVE error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return false;
            }
        }

        public async Task<bool> ExistsAsync(string key)
        {
            try
            {                var actual = Key(key);
                var data = await _cache.GetAsync(actual);
                var exists = data != null;
                _logger.LogDebug("Distributed cache EXISTS for {Key}: {Exists}", actual, exists);
                return exists;
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Distributed cache EXISTS error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
                return false;
            }
        }

        public async Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
        {
            var actual = Key(key);
            if (await ExistsAsync(key))
                return await GetAsync<T>(key);

            var sem = _locks.GetOrAdd(actual, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync();
            try
            {
                if (await ExistsAsync(key))
                    return await GetAsync<T>(key);

                var value = await factory();
                if (value != null)
                    await SetAsync(key, value, options);

                return value;
            }
            finally
            {
                sem.Release();
                _locks.TryRemove(actual, out _);
            }
        }

        public async Task RefreshAsync(string key)
        {
            try
            {                var actual = Key(key);
                await _cache.RefreshAsync(actual);
                _logger.LogDebug("Distributed cache REFRESH for {Key}", actual);
            }
            catch (Exception ex)
            {
                Metrics.RecordError();
                _logger.LogError(ex, "Distributed cache REFRESH error for {Key}", key);
                if (!_options.SuppressExceptions) throw;
            }
        }

        public async Task<T?> GetAndRemoveAsync<T>(string key)
        {
            var value = await GetAsync<T>(key);
            if (value != null)
                await RemoveAsync(key);
            return value;
        }

        public Task<IEnumerable<string>> GetKeysAsync(string pattern = "*")
        {
            // Not generally supported by IDistributedCache. Return empty and log.
            _logger.LogWarning("Distributed cache does not support key enumeration");
            return Task.FromResult(Enumerable.Empty<string>());
        }

        public Task ClearAsync()
        {
            _logger.LogWarning("Distributed cache CLEAR not supported by generic IDistributedCache");
            return Task.CompletedTask;
        }

        #region Helpers: Serialization & Compression

        private string Serialize<T>(T value)
        {
            return _options.SerializerType switch
            {
                JsonSerializerType.NewtonsoftJson => Newtonsoft.Json.JsonConvert.SerializeObject(value),
                _ => JsonSerializer.Serialize(value, _options.JsonOptions)
            };
        }

        private T? Deserialize<T>(string json)
        {
            return _options.SerializerType switch
            {
                JsonSerializerType.NewtonsoftJson => Newtonsoft.Json.JsonConvert.DeserializeObject<T>(json),
                _ => JsonSerializer.Deserialize<T>(json, _options.JsonOptions)
            };
        }

        private static byte[] Compress(byte[] data)
        {
            using var output = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }

        private static string DecompressToString(byte[] data)
        {
            using var input = new System.IO.MemoryStream(data);
            using var output = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress))
            {
                gzip.CopyTo(output);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }

        private DistributedCacheEntryOptions CreateDistributedCacheEntryOptions(CacheEntryOptions options)
        {
            var cacheOptions = new DistributedCacheEntryOptions();

            if (options.AbsoluteExpiration.HasValue)
                cacheOptions.SetAbsoluteExpiration(options.AbsoluteExpiration.Value);

            if (options.SlidingExpiration.HasValue)
                cacheOptions.SetSlidingExpiration(options.SlidingExpiration.Value);

            if (options.AbsoluteExpirationRelativeToNow.HasValue)
                cacheOptions.SetAbsoluteExpiration(DateTimeOffset.UtcNow + options.AbsoluteExpirationRelativeToNow.Value);

            return cacheOptions;
        }

        #endregion

        public IEasyCache WithScope(string scopeName) => new ScopedDistributedCache(this, scopeName);

        #region Scoped Distributed Cache
        private sealed class ScopedDistributedCache : IEasyCache
        {
            private readonly DistributedEasyCache _parent;
            private readonly string _scopePrefix;
            public CacheMetrics Metrics => _parent.Metrics;

            public ScopedDistributedCache(DistributedEasyCache parent, string scopeName)
            {
                _parent = parent;
                _scopePrefix = scopeName + ":";
            }

            private string ScopedKey(string key) => _scopePrefix + key;

            public Task<T?> GetAsync<T>(string key) => _parent.GetAsync<T>(ScopedKey(key));
            public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null) => _parent.SetAsync(ScopedKey(key), value, options);
            public Task<bool> RemoveAsync(string key) => _parent.RemoveAsync(ScopedKey(key));
            public Task<bool> ExistsAsync(string key) => _parent.ExistsAsync(ScopedKey(key));
            public Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
                => _parent.GetOrSetAsync(ScopedKey(key), () => factory(), options);
            public Task<IEnumerable<string>> GetKeysAsync(string pattern = "*") => _parent.GetKeysAsync(pattern);
            public Task ClearAsync() => _parent.ClearAsync();
            public IEasyCache WithScope(string scopeName) => _parent.WithScope(_scopePrefix + scopeName);
        }
        #endregion
    }

    #endregion

    #region Multi-level Cache

    public class MultiLevelEasyCache : IEasyCache
    {
        private readonly IEasyCache _primaryCache;
        private readonly IEasyCache _secondaryCache;
        private readonly ILogger<MultiLevelEasyCache> _logger;

        public CacheMetrics Metrics => _primaryCache.Metrics; // primary metrics as representative

        public MultiLevelEasyCache(IEasyCache primaryCache, IEasyCache secondaryCache, ILogger<MultiLevelEasyCache> logger)
        {
            _primaryCache = primaryCache;
            _secondaryCache = secondaryCache;
            _logger = logger;
        }

        public async Task<T?> GetAsync<T>(string key)
        {
            var value = await _primaryCache.GetAsync<T>(key);
            if (value != null)
            {
                _logger.LogDebug("L1 cache hit for {Key}", key);
                return value;
            }

            value = await _secondaryCache.GetAsync<T>(key);
            if (value != null)
            {
                _logger.LogDebug("L2 cache hit for {Key}", key);
                await _primaryCache.SetAsync(key, value);
                return value;
            }

            _logger.LogDebug("Cache miss for {Key}", key);
            return default;
        }

        public async Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null)
        {
            await Task.WhenAll(
                _primaryCache.SetAsync(key, value, options),
                _secondaryCache.SetAsync(key, value, options)
            );
            _logger.LogDebug("Multi-level cache set for {Key}", key);
        }

        public async Task<bool> RemoveAsync(string key)
        {
            var results = await Task.WhenAll(
                _primaryCache.RemoveAsync(key),
                _secondaryCache.RemoveAsync(key)
            );
            return results.All(r => r);
        }

        public async Task<bool> ExistsAsync(string key)
        {
            return await _primaryCache.ExistsAsync(key) || await _secondaryCache.ExistsAsync(key);
        }

        public async Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
        {
            var value = await GetAsync<T>(key);
            if (value != null) return value;

            var result = await factory();
            if (result != null)
                await SetAsync(key, result, options);
            return result;
        }

        public async Task<IEnumerable<string>> GetKeysAsync(string pattern = "*")
        {
            var pk = await _primaryCache.GetKeysAsync(pattern);
            var sk = await _secondaryCache.GetKeysAsync(pattern);
            return pk.Union(sk).Distinct();
        }

        public async Task ClearAsync() => await Task.WhenAll(_primaryCache.ClearAsync(), _secondaryCache.ClearAsync());

        public IEasyCache WithScope(string scopeName) => new ScopedMultiLevelCache(this, scopeName);

        private sealed class ScopedMultiLevelCache : IEasyCache
        {
            private readonly MultiLevelEasyCache _parent;
            private readonly string _scopePrefix;
            public CacheMetrics Metrics => _parent.Metrics;

            public ScopedMultiLevelCache(MultiLevelEasyCache parent, string scopeName)
            {
                _parent = parent;
                _scopePrefix = scopeName + ":";
            }

            private string ScopedKey(string key) => _scopePrefix + key;

            public Task<T?> GetAsync<T>(string key) => _parent.GetAsync<T>(ScopedKey(key));
            public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null) => _parent.SetAsync(ScopedKey(key), value, options);
            public Task<bool> RemoveAsync(string key) => _parent.RemoveAsync(ScopedKey(key));
            public Task<bool> ExistsAsync(string key) => _parent.ExistsAsync(ScopedKey(key));
            public Task<T?> GetOrSetAsync<T>(string key, Func<Task<T>> factory, CacheEntryOptions? options = null)
                => _parent.GetOrSetAsync(ScopedKey(key), () => factory(), options);
            public Task<IEnumerable<string>> GetKeysAsync(string pattern = "*") => _parent.GetKeysAsync(pattern);
            public Task ClearAsync() => _parent.ClearAsync();
            public IEasyCache WithScope(string scopeName) => _parent.WithScope(_scopePrefix + scopeName);
        }
    }

    #endregion

    #region Manager & Extensions

    public class EasyCacheManager
    {
        private readonly ConcurrentDictionary<string, IEasyCache> _caches = new();
        private readonly ILogger<EasyCacheManager> _logger;

        public EasyCacheManager(ILogger<EasyCacheManager> logger) => _logger = logger;

        public void RegisterCache(string name, IEasyCache cache)
        {
            _caches[name] = cache;
            _logger.LogInformation("Registered cache: {CacheName}", name);
        }

        public IEasyCache GetCache(string name)
        {
            if (_caches.TryGetValue(name, out var cache)) return cache;
            throw new InvalidOperationException($"Cache '{name}' not registered");
        }

        public IEnumerable<string> GetCacheNames() => _caches.Keys;

        public async Task ClearAllAsync()
        {
            foreach (var cache in _caches.Values)
                await cache.ClearAsync();
            _logger.LogInformation("All caches cleared");
        }
    }

    public static class EasyCacheExtensions
    {
        public static async Task<T?> GetOrAddAsync<T>(
            this IMemoryCache cache,
            object key,
            Func<Task<T>> factory,
            CacheEntryOptions? options = null)
        {
            if (cache.TryGetValue(key, out T? existing))
                return existing;

            var value = await factory();
            if (value != null)
            {
                var cacheOptions = CreateMemoryCacheEntryOptions(options);
                cache.Set(key, value, cacheOptions);
            }
            return value;
        }

        public static Task<T?> GetOrSetAsync<T>(
            this IEasyCache cache,
            string key,
            Func<Task<T>> factory,
            TimeSpan? expiration = null) =>
            cache.GetOrSetAsync(key, factory, expiration.HasValue ? new CacheEntryOptions { AbsoluteExpirationRelativeToNow = expiration } : null);

        public static async Task<T> GetOrSetAsync<T>(
            this IEasyCache cache,
            string key,
            Func<Task<T>> factory,
            T defaultValue,
            TimeSpan? expiration = null)
        {
            var value = await cache.GetOrSetAsync(key, factory, expiration.HasValue ? new CacheEntryOptions { AbsoluteExpirationRelativeToNow = expiration } : null);
            return value ?? defaultValue;
        }

        public static async Task<bool> SetWithExpirationAsync<T>(
            this IEasyCache cache,
            string key,
            T value,
            TimeSpan expiration)
        {
            var options = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = expiration };
            await cache.SetAsync(key, value, options);
            return true;
        }

        public static async Task<T?> GetAndRemoveAsync<T>(this IEasyCache cache, string key)
        {
            var value = await cache.GetAsync<T>(key);
            if (value != null)
                await cache.RemoveAsync(key);
            return value;
        }

        public static async Task<bool> AddAsync<T>(
            this IEasyCache cache,
            string key,
            T value,
            TimeSpan? expiration = null)
        {
            if (await cache.ExistsAsync(key)) return false;
            await cache.SetAsync(key, value, new CacheEntryOptions { AbsoluteExpirationRelativeToNow = expiration });
            return true;
        }

        public static async Task<IReadOnlyDictionary<string, T?>> GetMultipleAsync<T>(
            this IEasyCache cache,
            IEnumerable<string> keys)
        {
            var results = new Dictionary<string, T?>();
            foreach (var key in keys)
                results[key] = await cache.GetAsync<T>(key);
            return results;
        }

        public static async Task SetMultipleAsync<T>(
            this IEasyCache cache,
            IDictionary<string, T> values,
            CacheEntryOptions? options = null)
        {
            foreach (var (key, value) in values)
                await cache.SetAsync(key, value, options);
        }

        private static MemoryCacheEntryOptions CreateMemoryCacheEntryOptions(CacheEntryOptions? options)
        {
            var cacheOptions = new MemoryCacheEntryOptions();

            if (options?.AbsoluteExpiration.HasValue == true)
                cacheOptions.SetAbsoluteExpiration(options.AbsoluteExpiration.Value);

            if (options?.SlidingExpiration.HasValue == true)
                cacheOptions.SetSlidingExpiration(options.SlidingExpiration.Value);

            if (options?.AbsoluteExpirationRelativeToNow.HasValue == true)
                cacheOptions.SetAbsoluteExpiration(DateTimeOffset.UtcNow + options.AbsoluteExpirationRelativeToNow.Value);

            cacheOptions.SetPriority(options?.Priority ?? CacheItemPriority.Normal);

            if (options?.Size.HasValue == true)
                cacheOptions.SetSize(options.Size.Value);

            return cacheOptions;
        }
    }

    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddEasyMemoryCache(
            this IServiceCollection services,
            Action<CacheOptions>? configure = null)
        {
            var options = new CacheOptions();
            configure?.Invoke(options);
            services.AddMemoryCache();
            services.AddSingleton(options);
            services.AddSingleton<MemoryEasyCache>();
            services.AddSingleton<IEasyCache>(sp => sp.GetRequiredService<MemoryEasyCache>());

            return services;
        }

        public static IServiceCollection AddEasyDistributedCache(
            this IServiceCollection services,
            Action<CacheOptions>? configure = null)
        {
            var options = new CacheOptions();
            configure?.Invoke(options);

            services.AddSingleton(options);
            services.AddSingleton<DistributedEasyCache>();
            services.AddSingleton<IDistributedEasyCache>(sp => sp.GetRequiredService<DistributedEasyCache>());
            services.AddSingleton<IEasyCache>(sp => sp.GetRequiredService<IDistributedEasyCache>());

            return services;
        }

        public static IServiceCollection AddEasyMultiLevelCache(
            this IServiceCollection services,
            Action<CacheOptions>? configure = null)
        {
            var options = new CacheOptions();
            configure?.Invoke(options);

            // Ensure inner caches are registered
            services.AddEasyMemoryCache(_ => { });
            services.AddEasyDistributedCache(_ => { });

            services.AddSingleton<MultiLevelEasyCache>(sp => new MultiLevelEasyCache(
                sp.GetRequiredService<MemoryEasyCache>(),
                sp.GetRequiredService<DistributedEasyCache>(),
                sp.GetRequiredService<ILogger<MultiLevelEasyCache>>()
            ));

            services.AddSingleton<IEasyCache>(sp => sp.GetRequiredService<MultiLevelEasyCache>());

            return services;
        }

        public static IServiceCollection AddEasyCacheManager(this IServiceCollection services)
        {
            services.AddSingleton<EasyCacheManager>();
            return services;
        }
    }

    #endregion
}
