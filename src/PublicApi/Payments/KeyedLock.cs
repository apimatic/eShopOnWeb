using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns inside this process. Entries are reference counted and removed when the
/// last holder/waiter leaves, so the map never outgrows the set of in-flight keys.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct);
        }
        catch
        {
            Release(key, entry, held: false);
            throw;
        }
        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held) entry.Gate.Release();
        lock (_entries)
        {
            if (--entry.Users == 0) _entries.Remove(key);
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedLock _owner; private readonly string _key; private readonly Entry _entry; private int _done;
        public Releaser(KeyedLock owner, string key, Entry entry) { _owner = owner; _key = key; _entry = entry; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) _owner.Release(_key, _entry, held: true);
        }
    }
}
