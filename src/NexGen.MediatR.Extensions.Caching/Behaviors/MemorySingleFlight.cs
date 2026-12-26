using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;

namespace NexGen.MediatR.Extensions.Caching.Behaviors;

// State follows the actual memory-cache instance, including when a cache is shared by providers.
internal static class MemorySingleFlight
{
    private static readonly ConditionalWeakTable<IMemoryCache, Gates> Caches = new();
    private static readonly AsyncLocal<Node?> Current = new();

    internal static async Task<T> RunAsync<T>(IMemoryCache cache, string key, Func<Task<T>> action, CancellationToken token)
    {
        var gates = Caches.GetValue(cache, _ => new Gates());
        // Nested requests bypass the gate to prevent cycles across different keys.
        if (Current.Value is not null)
            return await action().ConfigureAwait(false);

        Entry entry;
        lock (gates.Entries)
        {
            if (!gates.Entries.TryGetValue(key, out entry!))
                gates.Entries.Add(key, entry = new Entry());
            entry.Users++;
        }

        var acquired = false;
        try
        {
            await entry.Semaphore.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var previous = Current.Value;
            Current.Value = new Node(gates, key, previous);
            try { return await action().ConfigureAwait(false); }
            finally { Current.Value = previous; }
        }
        finally
        {
            lock (gates.Entries)
            {
                if (acquired) entry.Semaphore.Release();
                if (--entry.Users == 0)
                {
                    gates.Entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
            }
        }
    }

    private sealed class Gates { internal readonly Dictionary<string, Entry> Entries = new(); }
    private sealed class Entry { internal readonly SemaphoreSlim Semaphore = new(1, 1); internal int Users; }
    private sealed record Node(Gates Gates, string Key, Node? Parent);
}
