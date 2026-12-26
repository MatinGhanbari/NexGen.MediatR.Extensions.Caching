using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NexGen.MediatR.Extensions.Caching.Attributes;
using NexGen.MediatR.Extensions.Caching.Behaviors;
using NexGen.MediatR.Extensions.Caching.Configurations;
using NexGen.MediatR.Extensions.Caching.Contracts;

namespace NexGen.MediatR.Extensions.Caching.UnitTest.Behaviors;

public sealed class SingleFlightTests
{
    [RequestOutputCache(["single-flight"])]
    private sealed record Query(int Id) : IRequest<string>;

    private static ServiceProvider Provider(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMediatROutputCache(o => o.UseMemoryCache(m => m.EnableSingleFlight = enabled));
        return services.BuildServiceProvider();
    }

    private static RequestOutputCacheBehavior<Query, string> Behavior(IServiceProvider provider) =>
        new(provider.GetRequiredService<IRequestOutputCache<Query, string>>());

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task SameKey_OnlyCoalescesWhenEnabled(bool enabled, int expected)
    {
        using var provider = Provider(enabled);
        using var scope1 = provider.CreateScope();
        using var scope2 = provider.CreateScope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Handler(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return "ok";
        }
        var first = Behavior(scope1.ServiceProvider).Handle(new Query(1), Handler);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Behavior(scope2.ServiceProvider).Handle(new Query(1), Handler);
        Assert.Equal(expected, calls);
        release.SetResult();
        Assert.Equal(new[] { "ok", "ok" }, await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, calls);
    }

    [Fact]
    public async Task DifferentKeysAndDifferentCaches_DoNotBlockEachOther()
    {
        using var provider = Provider(true);
        using var otherProvider = Provider(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Slow(CancellationToken token) { entered.SetResult(); await release.Task.WaitAsync(token); return "slow"; }
        var first = Behavior(provider).Handle(new Query(1), Slow);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("different", await Behavior(provider).Handle(new Query(2), _ => Task.FromResult("different")).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("other", await Behavior(otherProvider).Handle(new Query(1), _ => Task.FromResult("other")).WaitAsync(TimeSpan.FromSeconds(5)));
        release.SetResult();
        await first;
    }

    [Fact]
    public async Task WaitingCancellationAndHandlerFailure_AllowRetry()
    {
        using var provider = Provider(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Fail(CancellationToken token) { entered.SetResult(); await release.Task.WaitAsync(token); throw new InvalidOperationException("failed"); }
        var first = Behavior(provider).Handle(new Query(3), Fail);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource();
        var cancelled = Behavior(provider).Handle(new Query(3), _ => Task.FromResult("unexpected"), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var retry = Behavior(provider).Handle(new Query(3), _ => Task.FromResult("retry"));
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal("retry", await retry.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ResponsesRejectedByPredicate_AreNotShared()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMediatROutputCache(o =>
        {
            o.UseMemoryCache(m => m.EnableSingleFlight = true);
            o.CacheWhen<Query, string>(_ => false);
        });
        using var provider = services.BuildServiceProvider();
        var behavior = new RequestOutputCacheBehavior<Query, string>(
            provider.GetRequiredService<IRequestOutputCache<Query, string>>(),
            conditions: provider.GetRequiredService<RequestOutputCacheConditions>());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Handler(CancellationToken token)
        {
            var call = Interlocked.Increment(ref calls);
            entered.TrySetResult();
            if (call == 1) await release.Task.WaitAsync(token);
            return call.ToString();
        }
        var first = behavior.Handle(new Query(7), Handler);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = behavior.Handle(new Query(7), Handler);
        release.SetResult();
        Assert.Equal(new[] { "1", "2" }, await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NestedOppositeKeys_DoNotDeadlock()
    {
        using var provider = Provider(true);
        var behavior = Behavior(provider);
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        async Task<string> Nested(int key, CancellationToken token)
        {
            if (Interlocked.Increment(ref entries) == 2) bothEntered.TrySetResult();
            await bothEntered.Task.WaitAsync(token);
            return await behavior.Handle(new Query(key), _ => Task.FromResult("nested"), token);
        }
        var first = behavior.Handle(new Query(10), token => Nested(11, token));
        var second = behavior.Handle(new Query(11), token => Nested(10, token));
        Assert.Equal(new[] { "nested", "nested" }, await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ReentrantKey_DoesNotDeadlock()
    {
        using var provider = Provider(true);
        var behavior = Behavior(provider);
        var result = await behavior.Handle(new Query(4), _ => behavior.Handle(new Query(4), _ => Task.FromResult("nested"))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("nested", result);
    }
}
