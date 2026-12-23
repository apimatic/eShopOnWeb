using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Asynchronous mutual exclusion per key. Used to serialize the subscribe flow per shopper so
/// that concurrent requests from the same user (double click, two tabs) run one after another
/// inside a single API instance. Entries are reference counted and removed when idle, so the
/// lock table does not grow with the number of users.
/// </summary>
/// <remarks>
/// This is a per-process optimisation only. Correctness across several API instances is provided
/// by the billing system itself (unique customer reference + duplicate-request token).
/// </remarks>
public sealed class KeyedAsyncLock
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        return (await TryAcquireAsync(key, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// Acquires the lock for <paramref name="key"/>, giving up after <paramref name="timeout"/>.
    /// Returns null when the lock could not be obtained in time.
    /// </summary>
    public async Task<IDisposable?> TryAcquireAsync(string key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }
            entry.RefCount++;
        }

        bool acquired;
        try
        {
            acquired = await entry.Semaphore.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Forget(key, entry);
            throw;
        }

        if (!acquired)
        {
            Forget(key, entry);
            return null;
        }

        return new Releaser(this, key, entry);
    }

    /// <summary>Number of keys currently held or awaited. Exposed for diagnostics and tests.</summary>
    public int ActiveKeyCount
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private void Forget(string key, Entry entry)
    {
        lock (_entries)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedAsyncLock _owner;
        private readonly string _key;
        private Entry? _entry;

        public Releaser(KeyedAsyncLock owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry is null)
            {
                return;
            }

            entry.Semaphore.Release();
            _owner.Forget(_key, entry);
        }
    }
}
