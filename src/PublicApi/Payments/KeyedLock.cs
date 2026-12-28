using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns inside this process (a double click waits for the first request and then finds
/// its result). Nothing is persisted: PayPal's own record and the order's stored PayPal ids settle everything else.
/// </summary>
public sealed class KeyedLock
{
    private readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> _gates = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        SemaphoreSlim gate;
        lock (_gates)
        {
            _gates.TryGetValue(key, out var entry);
            gate = entry.Gate ?? new SemaphoreSlim(1, 1);
            _gates[key] = (gate, entry.Users + 1);
        }
        try { await gate.WaitAsync(ct); }
        catch { Release(key, gate, wasHeld: false); throw; }
        return new Releaser(this, key, gate);
    }

    private void Release(string key, SemaphoreSlim gate, bool wasHeld)
    {
        if (wasHeld) gate.Release();
        lock (_gates)
        {
            var entry = _gates[key];
            if (entry.Users <= 1) _gates.Remove(key); else _gates[key] = (entry.Gate, entry.Users - 1);
        }
    }

    private sealed class Releaser(KeyedLock owner, string key, SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(key, gate, true); }
    }
}
