using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// In-process turn-taking per key (e.g. one order). Nothing is persisted: a crash or restart leaves no
/// stale claim behind; PayPal's own record (and our stored ids) settle the rest.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry { public readonly SemaphoreSlim Sem = new(1, 1); public int Refs; }
    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            entry = _entries.GetOrAdd(key, _ => new Entry());
            entry.Refs++;
        }
        try { await entry.Sem.WaitAsync(ct); }
        catch { Release(key, entry, false); throw; }
        return new Releaser(() => Release(key, entry, true));
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held) entry.Sem.Release();
        lock (_entries)
        {
            if (--entry.Refs == 0) _entries.TryRemove(key, out _);
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) release(); }
    }
}
