using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Per-key mutual exclusion inside this process. Entries are reference counted and removed when the last
/// holder leaves, so the map never grows with the number of keys ever seen.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry { public readonly SemaphoreSlim Gate = new(1, 1); public int Users; }
    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> action, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries[key] = entry = new Entry();
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(ct);
            try { return await action(); }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (_entries)
            {
                if (--entry.Users == 0) _entries.Remove(key);
            }
        }
    }

    public int ActiveKeys { get { lock (_entries) return _entries.Count; } }
}
