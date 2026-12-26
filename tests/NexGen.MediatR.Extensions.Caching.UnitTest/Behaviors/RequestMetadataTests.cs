using FluentResults;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NexGen.MediatR.Extensions.Caching.Attributes;
using NexGen.MediatR.Extensions.Caching.Behaviors;
using NexGen.MediatR.Extensions.Caching.Contracts;
using NexGen.MediatR.Extensions.Caching.Eviction;

namespace NexGen.MediatR.Extensions.Caching.UnitTest.Behaviors;

public sealed class RequestMetadataTests
{
    [Fact]
    public async Task CachedMetadata_IsResolvedOnce_AndTagsAreIsolated()
    {
        var cache = new MutatingCache();
        var behavior = new RequestOutputCacheBehavior<Query, string>(cache);
        for (var i = 0; i < 100; i++)
            await behavior.Handle(new Query(), _ => Task.FromResult("value"));

        Assert.Equal(1, CountingAttribute.Constructions);
        Assert.Equal(100, cache.TagsSeen.Count);
        Assert.All(cache.TagsSeen, tag => Assert.Equal("original", tag));
        Assert.All(cache.Expirations, expiration => Assert.Equal(42, expiration));
    }

    [Fact]
    public async Task EvictionMetadata_DoesNotChangeBetweenCalls()
    {
        var invalidator = new MutatingInvalidator();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var behavior = new RequestOutputCacheEvictBehavior<Command, string>(new(invalidator, provider));
        for (var i = 0; i < 3; i++)
            await behavior.Handle(new Command(), _ => Task.FromResult("ok"));
        Assert.Equal(new[] { "original", "original", "original" }, invalidator.TagsSeen);

        var noAttribute = new RequestOutputCacheEvictBehavior<PlainCommand, string>(new(invalidator, provider));
        await noAttribute.Handle(new PlainCommand(), _ => Task.FromResult("ok"));
        Assert.Equal(3, invalidator.TagsSeen.Count);
    }

    private sealed class CountingAttribute() : RequestOutputCacheAttribute(["original"], 42)
    {
        public static int Constructions;
        private readonly int _ = Interlocked.Increment(ref Constructions);
    }
    [Counting] private sealed record Query : IRequest<string>;
    [RequestOutputCacheEvict("original")] private sealed record Command : IRequest<string>;
    private sealed record PlainCommand : IRequest<string>;

    private sealed class MutatingCache : IRequestOutputCache<Query, string>
    {
        public List<string> TagsSeen { get; } = [];
        public List<int> Expirations { get; } = [];
        public Task<Result<string>> GetAsync(Query request, CancellationToken cancellationToken = default) => Task.FromResult(Result.Fail<string>("miss"));
        public Task<Result> SetAsync(Query request, string response, IEnumerable<string>? tags = null, int expirationInSeconds = default, CancellationToken cancellationToken = default)
        {
            var array = Assert.IsType<string[]>(tags);
            TagsSeen.Add(array[0]);
            Expirations.Add(expirationInSeconds);
            array[0] = "mutated";
            return Task.FromResult(Result.Ok());
        }
        public Task<Result> EvictByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default) => Task.FromResult(Result.Ok());
        public Task<Result> FlushAll(CancellationToken cancellationToken = default) => Task.FromResult(Result.Ok());
    }
    private sealed class MutatingInvalidator : IRequestOutputCacheInvalidator
    {
        public List<string> TagsSeen { get; } = [];
        public Task<Result> EvictByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
        {
            var array = Assert.IsType<string[]>(tags);
            TagsSeen.Add(array[0]);
            array[0] = "mutated";
            return Task.FromResult(Result.Ok());
        }
        public Task<Result> FlushAll(CancellationToken cancellationToken = default) => Task.FromResult(Result.Ok());
    }
}
