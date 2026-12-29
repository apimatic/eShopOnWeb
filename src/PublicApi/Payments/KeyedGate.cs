using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns inside this process. Nothing is stored that can outlive a request:
/// the database row and PayPal's own record settle every repeat (other instances, restarts, dropped calls).
/// </summary>
public sealed class KeyedGate
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Turn = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken ct = default)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
                _entries[key] = entry = new Entry();
            entry.Users++;
        }

        try
        {
            await entry.Turn.WaitAsync(ct);
            try
            {
                return await work();
            }
            finally
            {
                entry.Turn.Release();
            }
        }
        finally
        {
            lock (_entries)
            {
                if (--entry.Users == 0)
                    _entries.Remove(key);
            }
        }
    }
}
