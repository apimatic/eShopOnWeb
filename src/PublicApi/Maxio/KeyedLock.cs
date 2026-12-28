using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>In-process per-key mutual exclusion; entries are removed once nobody holds or awaits them.</summary>
public sealed class KeyedLock
{
    private sealed class Entry { public readonly SemaphoreSlim Gate = new(1, 1); public int Users; }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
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
            _entries.TryRemove(new System.Collections.Generic.KeyValuePair<string, Entry>(key, entry));
        }

        try { await entry.Gate.WaitAsync(ct); }
        catch { Release(key, entry, held: false); throw; }
        return new Releaser(() => Release(key, entry, held: true));
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held) entry.Gate.Release();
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
        private Action? _release;
        public Releaser(Action release) => _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
