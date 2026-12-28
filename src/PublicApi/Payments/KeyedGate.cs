using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// In-process FIFO turn-taking per key. Entries are reference counted and removed when the last holder/waiter leaves,
/// so the map never grows with the number of orders or shoppers. It holds no state a crash could leave behind.
/// </summary>
public sealed class KeyedGate
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new();

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Refs;
    }

    public async Task<IDisposable> EnterAsync(string key, CancellationToken ct = default)
    {
        Entry entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out entry!))
                _entries[key] = entry = new Entry();
            entry.Refs++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, entry, release: false);
            throw;
        }
        return new Releaser(this, key, entry);
    }

    private void Leave(string key, Entry entry, bool release)
    {
        if (release) entry.Semaphore.Release();
        lock (_lock)
        {
            if (--entry.Refs == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedGate _gate; private readonly string _key; private readonly Entry _entry; private int _done;
        public Releaser(KeyedGate g, string k, Entry e) { _gate = g; _key = k; _entry = e; }
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) _gate.Leave(_key, _entry, release: true); }
    }

    public int Count { get { lock (_lock) return _entries.Count; } }
}
