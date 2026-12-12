using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Callers that share a key take turns inside this process (one at a time, FIFO-ish), so a double-click or two
/// tabs never race each other to the billing system. Entries are reference-counted and removed when the last
/// holder leaves; nothing outlives the request or the process — the billing system's own record is what settles
/// repeats across instances and restarts.
/// </summary>
public sealed class KeyedTurns
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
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

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry, heldSemaphore: false);
            throw;
        }

        return new Turn(this, key, entry);
    }

    /// <summary>Number of keys currently tracked (for tests/diagnostics).</summary>
    public int TrackedKeyCount
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private void Release(string key, Entry entry, bool heldSemaphore)
    {
        if (heldSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_entries)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                _entries.Remove(key);
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class Turn : IDisposable
    {
        private KeyedTurns? _owner;
        private readonly string _key;
        private readonly Entry _entry;

        public Turn(KeyedTurns owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(_key, _entry, heldSemaphore: true);
        }
    }
}
