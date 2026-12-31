using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Serializes billing writes per shopper so that a double-click is handled one request at a time.
/// This covers a single application instance; across instances the billing system's unique references
/// are what prevent duplicates. Register as a singleton.
/// </summary>
public class SubscriberLock
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string reference, CancellationToken cancellationToken = default)
    {
        Entry? entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(reference, out entry))
            {
                _entries[reference] = entry = new Entry();
            }
            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(reference, entry);
            throw;
        }

        return new Releaser(this, reference, entry);
    }

    private void Leave(string reference, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(reference);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SubscriberLock _owner;
        private readonly string _reference;
        private Entry? _entry;

        public Releaser(SubscriberLock owner, string reference, Entry entry)
        {
            _owner = owner;
            _reference = reference;
            _entry = entry;
        }

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry is null) return;

            entry.Semaphore.Release();
            _owner.Leave(_reference, entry);
        }
    }
}
