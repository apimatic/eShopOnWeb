using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles every write against the provider's own record: callers of one key take turns in this process,
/// then find -> (write) -> on refusal / dropped connection / timeout find again. Holds no state that outlives a
/// request: a key's gate is removed when its last waiter leaves.
/// </summary>
public sealed class Converge
{
    private sealed class Gate
    {
        public readonly SemaphoreSlim Turn = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Gate> _gates = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Gate gate;
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out gate!))
                _gates[key] = gate = new Gate();
            gate.Users++;
        }

        try
        {
            await gate.Turn.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
                {
                    if (await find(ct) is { } landed) return landed;
                    throw;
                }
            }
            finally
            {
                gate.Turn.Release();
            }
        }
        finally
        {
            lock (_gates)
            {
                if (--gate.Users == 0) _gates.Remove(key);
            }
        }
    }
}
