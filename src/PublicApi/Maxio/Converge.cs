using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Converges repeats of one intent on the provider's own record.
/// Callers of the same key take turns in-process; the provider's record settles
/// the rest (other instances, restarts, dropped calls).
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new(StringComparer.Ordinal);

    public async Task<T> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        try
        {
            if (await find(cancellationToken) is { } done)
            {
                return done;
            }

            try
            {
                return await write(cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.IsCallerError || ex.Transient)
            {
                if (await find(cancellationToken) is { } landed)
                {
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
