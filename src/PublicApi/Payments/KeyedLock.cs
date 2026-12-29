using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Callers of one key take turns inside this process. Holds nothing once the last holder leaves.</summary>
public sealed class KeyedLock
{
    private readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> _gates = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        SemaphoreSlim gate;
        lock (_gates)
        {
            _gates.TryGetValue(key, out var entry);
            gate = entry.Gate ?? new SemaphoreSlim(1, 1);
            _gates[key] = (gate, entry.Users + 1);
        }

        try
        {
            await gate.WaitAsync(ct);
        }
        catch
        {
            Leave(key);
            throw;
        }
        return new Releaser(this, key, gate);
    }

    private void Leave(string key)
    {
        lock (_gates)
        {
            var (gate, users) = _gates[key];
            if (users <= 1) { _gates.Remove(key); gate.Dispose(); }
            else _gates[key] = (gate, users - 1);
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedLock _owner; private readonly string _key; private readonly SemaphoreSlim _gate; private int _done;
        public Releaser(KeyedLock owner, string key, SemaphoreSlim gate) { _owner = owner; _key = key; _gate = gate; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            _gate.Release();
            _owner.Leave(_key);
        }
    }
}
