using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns inside this process. Nothing is persisted: the provider's record (and our
/// own rows, written only after the provider answered) settle repeats across restarts and instances.
/// </summary>
public sealed class KeyedGate
{
    private readonly Dictionary<string, (SemaphoreSlim Sem, int Users)> _turns = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work)
    {
        SemaphoreSlim sem;
        lock (_turns)
        {
            _turns.TryGetValue(key, out var entry);
            sem = entry.Sem ?? new SemaphoreSlim(1, 1);
            _turns[key] = (sem, entry.Users + 1);
        }

        await sem.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            sem.Release();
            lock (_turns)
            {
                var entry = _turns[key];
                if (entry.Users <= 1) _turns.Remove(key);
                else _turns[key] = (entry.Sem, entry.Users - 1);
            }
        }
    }
}
