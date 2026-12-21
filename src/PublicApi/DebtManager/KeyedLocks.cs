using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>
/// Lets requests for the same key take turns inside this process (a double tap, a re-sent request).
/// Entries are removed as soon as nobody holds or waits for them, so the app can run for weeks without
/// the table growing, and nothing outlives the process: Spinwheel's record settles the rest.
/// </summary>
public sealed class KeyedLocks
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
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
            await entry.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, entry, held: false);
            throw;
        }
        return new Releaser(this, key, entry);
    }

    public int ActiveKeys
    {
        get { lock (_entries) return _entries.Count; }
    }

    private void Leave(string key, Entry entry, bool held)
    {
        if (held) entry.Semaphore.Release();
        lock (_entries)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class Releaser : IDisposable
    {
        private KeyedLocks? _owner;
        private readonly string _key;
        private readonly Entry _entry;

        public Releaser(KeyedLocks owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Leave(_key, _entry, held: true);
        }
    }
}
