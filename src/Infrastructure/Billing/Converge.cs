using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settles a write against the provider's own record: callers of one key take turns in this process,
/// find first, write, and after a refusal or dropped call find again. Holds no state that can go stale.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct, Action<Exception>? onRecover = null) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await find(ct).ConfigureAwait(false) is { } done) return done;
            try
            {
                return await write(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                // Server errors (5xx) are also ambiguous: look before reporting failure.
                if (await find(ct).ConfigureAwait(false) is { } landed)
                {
                    onRecover?.Invoke(ex);
                    return landed;
                }
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
