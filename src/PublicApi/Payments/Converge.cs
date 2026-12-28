using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// One intent, one provider write, a success for every caller. Callers of one key take turns inside this
/// process; the provider's (and our persisted) record settles everything else: find first, write, and after a
/// refusal or a dropped call find again. Nothing is stored that could outlive the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    /// <param name="find">Looks for the finished result. <c>afterFailure</c> is true on the re-check after a failed write
    /// (then it may consult the provider as well).</param>
    public async Task<T> Once<T>(string key, Func<bool, Task<T?>> find, Func<Task<T>> write) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            if (await find(false) is { } done) return done;
            try
            {
                return await write();
            }
            catch (PaymentException)
            {
                // exists, taken, in progress, or it landed although the connection dropped
                T? landed = null;
                try { landed = await find(true); }
                catch (PaymentException) { /* the find is best-effort here: the write's own failure is what the caller must see */ }
                if (landed is not null) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
