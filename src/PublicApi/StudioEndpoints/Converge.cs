using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record. Callers of one key take turns
/// inside the process; the provider's record settles everything else. Nothing is stored that could go stale.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, Lazy<SemaphoreSlim>> _turns = new();

    public async Task<T> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new Lazy<SemaphoreSlim>(() => new SemaphoreSlim(1, 1))).Value;
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await find(ct).ConfigureAwait(false) is { } done)
            {
                return done;
            }

            try
            {
                return await write(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                                       // a 2xx whose body could not be read: the write may well have landed
                                       || (ex is ResponseDeserializationException read && (int)read.StatusCode is >= 200 and < 300))
            {
                // exists, taken, in progress, or it landed although the connection died
                if (await find(ct).ConfigureAwait(false) is { } landed)
                {
                    return landed;
                }

                throw;
            }
        }
        finally
        {
            turn.Release();
            // Entries are tiny; trim the map once it grows so a weeks-long process does not accumulate keys.
            if (_turns.Count > 5000)
            {
                foreach (var k in _turns.Keys)
                {
                    if (_turns.TryGetValue(k, out var l) && l.IsValueCreated && l.Value.CurrentCount == 1)
                    {
                        _turns.TryRemove(k, out _);
                    }
                }
            }
        }
    }
}
