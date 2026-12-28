using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Serialises work on one key inside this process (a double-click on /pay waits for the first request and then
/// sees its result). Nothing is persisted: across instances and restarts PayPal's own record, reached through
/// stable PayPal-Request-Id values and read-backs, settles repeats.
/// </summary>
public class KeyedLock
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
            lock (entry)
            {
                if (entry.Users >= 0) { entry.Users++; break; }
            }
            // entry was retired concurrently; retry with a fresh one
        }

        try { await entry.Gate.WaitAsync(ct); }
        catch { Release(key, entry); throw; }
        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry)
    {
        lock (entry)
        {
            entry.Users--;
            if (entry.Users == 0)
            {
                entry.Users = -1; // retired
                _entries.TryRemove(new System.Collections.Generic.KeyValuePair<string, Entry>(key, entry));
            }
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedLock _owner; private readonly string _key; private readonly Entry _entry; private int _done;
        public Releaser(KeyedLock owner, string key, Entry entry) { _owner = owner; _key = key; _entry = entry; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            _entry.Gate.Release();
            _owner.Release(_key, _entry);
        }
    }
}
