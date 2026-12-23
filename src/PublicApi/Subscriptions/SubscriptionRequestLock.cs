using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serializes subscription creation for the same local user and plan while allowing
/// unrelated customers to proceed independently.
/// </summary>
public sealed class SubscriptionRequestLock
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LockEntry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                _entries.Add(key, entry);
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new Releaser(this, key, entry);
        }
        catch
        {
            RemoveReference(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void RemoveReference(string key, LockEntry entry, bool releaseSemaphore)
    {
        lock (_gate)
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

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SubscriptionRequestLock _owner;
        private readonly string _key;
        private readonly LockEntry _entry;
        private int _disposed;

        public Releaser(SubscriptionRequestLock owner, string key, LockEntry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.RemoveReference(_key, _entry, releaseSemaphore: true);
            }
        }
    }
}
