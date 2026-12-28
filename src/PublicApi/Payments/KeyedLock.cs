using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns inside this process. Entries are reference-counted and removed
/// as soon as the last waiter leaves, so the map never outgrows the work in flight. Nothing about
/// a request outlives it: across instances and restarts the provider's own record settles repeats.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> action, CancellationToken ct = default)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
                _entries[key] = entry = new Entry();
            entry.Users++;
        }

        var held = false;
        try
        {
            await entry.Gate.WaitAsync(ct);
            held = true;
            return await action();
        }
        finally
        {
            if (held) entry.Gate.Release();
            lock (_entries)
            {
                if (--entry.Users == 0) _entries.Remove(key);
            }
        }
    }

    public int ActiveKeys { get { lock (_entries) return _entries.Count; } }
}

public static class Converge
{
    /// <summary>
    /// find (a record found is the success) -> else write -> when the write is refused or its outcome is
    /// unknown, find again and answer with what the provider holds; the error stands only if that comes back empty.
    /// </summary>
    public static async Task<T> OnceAsync<T>(Func<Task<T?>> find, Func<Task<T>> write) where T : class
    {
        if (await find() is { } done) return done;
        try
        {
            return await write();
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.ProviderRefusal)
        {
            if (await find() is { } landed) return landed;
            throw;
        }
    }
}
