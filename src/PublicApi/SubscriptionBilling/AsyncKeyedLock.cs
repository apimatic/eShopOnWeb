using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class AsyncKeyedLock
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async ValueTask<IDisposable> LockAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new Lease(this, key, entry);
        }
        catch
        {
            DropReference(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void DropReference(string key, Entry entry, bool releaseSemaphore)
    {
        lock (_sync)
        {
            if (releaseSemaphore)
            {
                entry.Semaphore.Release();
            }

            entry.References--;
            if (entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class Lease : IDisposable
    {
        private readonly AsyncKeyedLock _owner;
        private readonly string _key;
        private readonly Entry _entry;
        private bool _disposed;

        public Lease(AsyncKeyedLock owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.DropReference(_key, _entry, releaseSemaphore: true);
        }
    }
}
