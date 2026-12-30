using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Serialises callers of one key inside this process (a double-click, two tabs) so the second caller runs its
/// find-before-write only after the first has finished. Nothing outlives the request: the gate is released when the
/// holder disposes it and removed when no caller is waiting, so a crash or a dropped connection never leaves a
/// stale claim behind. Across instances the provider's own record (found by the key) is what converges.
/// </summary>
public sealed class KeyedTurns
{
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        Gate gate;
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out gate!))
            {
                gate = new Gate();
                _gates[key] = gate;
            }
            gate.Users++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, gate);
            throw;
        }

        return new Turn(this, key, gate);
    }

    private void Leave(string key, Gate gate)
    {
        lock (_gates)
        {
            gate.Users--;
            if (gate.Users == 0)
                _gates.Remove(key);
        }
    }

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class Turn : IDisposable
    {
        private readonly KeyedTurns _owner;
        private readonly string _key;
        private readonly Gate _gate;
        private int _disposed;

        public Turn(KeyedTurns owner, string key, Gate gate)
        {
            _owner = owner;
            _key = key;
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Semaphore.Release();
            _owner.Leave(_key, _gate);
        }
    }
}
