using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Callers of one key take turns inside this process. An entry exists only while someone holds or waits for it,
/// so the map never grows with the number of users or keys.
/// </summary>
public sealed class KeyedTurns
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public int Count { get { lock (_entries) return _entries.Count; } }

    public async Task<IDisposable> WaitAsync(string key, CancellationToken ct)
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
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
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
        if (release) entry.Gate.Release();
        lock (_entries)
        {
            if (--entry.Users == 0) _entries.Remove(key);
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedTurns _owner; private readonly string _key; private readonly Entry _entry; private int _done;
        public Releaser(KeyedTurns owner, string key, Entry entry) { _owner = owner; _key = key; _entry = entry; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) _owner.Leave(_key, _entry, release: true);
        }
    }
}
