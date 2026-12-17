using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public interface ISubscriptionLockProvider
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default);
}

public sealed class SubscriptionLockProvider : ISubscriptionLockProvider
{
    private readonly ConcurrentDictionary<string, LockEntry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        LockEntry entry;
        while (true)
        {
            entry = _entries.GetOrAdd(key, _ => new LockEntry());
            lock (entry)
            {
                if (entry.Removed)
                {
                    continue;
                }

                entry.RefCount++;
                break;
            }
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }

        return new Releaser(this, key, entry);
    }

    private void ReleaseReference(string key, LockEntry entry)
    {
        lock (entry)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                entry.Removed = true;
                _entries.TryRemove(key, out _);
            }
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
        public bool Removed { get; set; }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SubscriptionLockProvider _provider;
        private readonly string _key;
        private readonly LockEntry _entry;
        private bool _disposed;

        public Releaser(SubscriptionLockProvider provider, string key, LockEntry entry)
        {
            _provider = provider;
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
            _entry.Semaphore.Release();
            _provider.ReleaseReference(_key, _entry);
        }
    }
}
