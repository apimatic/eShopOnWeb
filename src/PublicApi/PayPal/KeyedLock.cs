using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// In-process turn-taking per key. Entries are reference counted and removed when the last
/// waiter leaves, so the map only holds keys currently in flight.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry { public readonly SemaphoreSlim Gate = new(1, 1); public int Users; }
    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        Entry e;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out e!)) _entries[key] = e = new Entry();
            e.Users++;
        }
        try { await e.Gate.WaitAsync(ct); }
        catch { Release(key, e, false); throw; }
        return new Releaser(this, key, e);
    }

    private void Release(string key, Entry e, bool held)
    {
        if (held) e.Gate.Release();
        lock (_entries)
        {
            if (--e.Users == 0) _entries.Remove(key);
        }
    }

    private sealed class Releaser(KeyedLock owner, string key, Entry entry) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(key, entry, true); }
    }
}
