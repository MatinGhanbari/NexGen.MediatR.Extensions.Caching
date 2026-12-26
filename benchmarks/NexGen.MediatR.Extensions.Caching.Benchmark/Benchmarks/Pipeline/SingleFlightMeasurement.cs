using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NexGen.MediatR.Extensions.Caching.Attributes;
using NexGen.MediatR.Extensions.Caching.Behaviors;
using NexGen.MediatR.Extensions.Caching.Configurations;
using NexGen.MediatR.Extensions.Caching.Contracts;

namespace NexGen.MediatR.Extensions.Caching.Benchmark.Benchmarks.Pipeline;

internal static class SingleFlightMeasurement
{
    [RequestOutputCache(["measurement"], expirationInSeconds: 30)]
    private sealed record Query(int Id) : IRequest<string>;

    public static async Task Run()
    {
        foreach (var enabled in new[] { false, true })
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatROutputCache(o => o.UseMemoryCache(m => m.EnableSingleFlight = enabled));
            using var provider = services.BuildServiceProvider();
            var behavior = new RequestOutputCacheBehavior<Query, string>(provider.GetRequiredService<IRequestOutputCache<Query, string>>());
            var calls = 0;
            async Task<string> Handler(CancellationToken token) { Interlocked.Increment(ref calls); await Task.Delay(20, token); return "ok"; }
            // Warm up serialization and the pipeline before measuring five independent cold keys.
            await behavior.Handle(new Query(-1), Handler);
            calls = 0;
            var clock = Stopwatch.StartNew();
            for (var key = 0; key < 5; key++)
                await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => behavior.Handle(new Query(key), Handler)));
            clock.Stop();
            Console.WriteLine($"single-flight={enabled}, requests=160, handler calls={calls}, elapsed={clock.Elapsed.TotalMilliseconds:F1} ms");
        }
    }
}
