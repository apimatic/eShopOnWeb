using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// In-process turn-taking per key. Callers of one key wait their turn; the PayPal/DB record settles the rest.
/// Entries are reference counted and removed as soon as nobody holds or awaits them.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry { public readonly SemaphoreSlim Gate = new(1, 1); public int Refs; }
    private readonly Dictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!)) { entry = new Entry(); _entries[key] = entry; }
            entry.Refs++;
        }
        try { await entry.Gate.WaitAsync(ct); }
        catch { Release(key, entry, false); throw; }
        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held) entry.Gate.Release();
        lock (_entries)
        {
            if (--entry.Refs == 0) _entries.Remove(key);
        }
    }

    public int ActiveKeys { get { lock (_entries) return _entries.Count; } }

    private sealed class Releaser : IDisposable
    {
        private KeyedLock? _owner; private readonly string _key; private readonly Entry _entry;
        public Releaser(KeyedLock owner, string key, Entry entry) { _owner = owner; _key = key; _entry = entry; }
        public void Dispose() { var o = Interlocked.Exchange(ref _owner, null); o?.Release(_key, _entry, true); }
    }
}
