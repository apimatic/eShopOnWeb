using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Serializes callers of the same key inside this process (one at a time per key). Nothing outlives the
/// request: a turn is released when it is disposed, and an idle key's gate is dropped, so a crash or a
/// dropped connection can never leave a stale lock that turns the next attempt away. The billing provider's
/// own record — not this class — is what settles repeats across processes and restarts.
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
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, gate, held: false);
            throw;
        }

        return new Turn(this, key, gate);
    }

    /// <summary>Number of keys currently tracked (for diagnostics and tests).</summary>
    public int ActiveKeys
    {
        get { lock (_gates) return _gates.Count; }
    }

    private void Leave(string key, Gate gate, bool held)
    {
        if (held) gate.Semaphore.Release();
        lock (_gates)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(key);
                gate.Semaphore.Dispose();
            }
        }
    }

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class Turn : IDisposable
    {
        private KeyedTurns? _owner;
        private readonly string _key;
        private readonly Gate _gate;

        public Turn(KeyedTurns owner, string key, Gate gate)
        {
            _owner = owner;
            _key = key;
            _gate = gate;
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(_key, _gate, held: true);
    }
}
