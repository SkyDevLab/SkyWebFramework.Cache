using Microsoft.Extensions.DependencyInjection;
using SkyWebFramework.Caching;

namespace SkyWebFramework.Cache.Tests;

public class CacheTests
{
    private static IEasyCache CreateMemoryCache()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddEasyMemoryCache(options =>
        {
            options.DefaultTtl = TimeSpan.FromMinutes(5);
            options.KeyPrefix = "test:";
        });

        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IEasyCache>();
    }

    [Fact]
    public async Task SetAndGetAsync_ReturnsStoredValue()
    {
        var cache = CreateMemoryCache();

        await cache.SetAsync("greeting", "hello-skyweb");
        var value = await cache.GetAsync<string>("greeting");

        Assert.Equal("hello-skyweb", value);
        Assert.True(await cache.ExistsAsync("greeting"));
    }

    [Fact]
    public async Task GetOrSetAsync_CachesFactoryResult()
    {
        var cache = CreateMemoryCache();
        var calls = 0;

        var first = await cache.GetOrSetAsync("counter", () =>
        {
            calls++;
            return Task.FromResult(42);
        });

        var second = await cache.GetOrSetAsync("counter", () =>
        {
            calls++;
            return Task.FromResult(99);
        });

        Assert.Equal(42, first);
        Assert.Equal(42, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task WithScope_IsolatesKeysByScope()
    {
        var cache = CreateMemoryCache();
        var scopeA = cache.WithScope("tenantA");
        var scopeB = cache.WithScope("tenantB");

        await scopeA.SetAsync("name", "Alpha");
        await scopeB.SetAsync("name", "Beta");

        Assert.Equal("Alpha", await scopeA.GetAsync<string>("name"));
        Assert.Equal("Beta", await scopeB.GetAsync<string>("name"));
    }
}
