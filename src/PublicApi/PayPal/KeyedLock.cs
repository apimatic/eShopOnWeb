using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// Serialises callers of one key inside this process (a double-click waits for the first request and then
/// finds its result). Nothing is persisted: the database row and PayPal's own record settle the rest, so a
/// crash can never leave a stale claim behind.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        Entry entry;
        while (true)
        {
            entry = _entries.GetOrAdd(key, _ => new Entry());
            Interlocked.Increment(ref entry.Users);
            // The entry may have been removed between GetOrAdd and increment; re-check it is still current.
            if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) break;
            Interlocked.Decrement(ref entry.Users);
        }

        try { await entry.Gate.WaitAsync(ct); }
        catch { Release(key, entry, false); throw; }
        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry, bool releaseGate)
    {
        if (releaseGate) entry.Gate.Release();
        if (Interlocked.Decrement(ref entry.Users) == 0)
        {
            _entries.TryRemove(new System.Collections.Generic.KeyValuePair<string, Entry>(key, entry));
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedLock _owner; private readonly string _key; private readonly Entry _entry; private int _done;
        public Releaser(KeyedLock owner, string key, Entry entry) { _owner = owner; _key = key; _entry = entry; }
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) _owner.Release(_key, _entry, true); }
    }
}
