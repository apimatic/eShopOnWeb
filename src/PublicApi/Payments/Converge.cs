using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Makes a repeated, raced or dropped write converge on one provider action: callers of one key take turns in
/// this process, a record found by the key is the success, otherwise write, and after a refusal or an unknown
/// outcome look again before reporting failure. Holds no state that can outlive a request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<Task<T?>> find, Func<Task<T>> write) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            if (await find() is { } done) return done;
            try { return await write(); }
            catch (PayPalException ex) when (ex.UnknownOutcome || ex.IsClientRefusal)
            {
                if (await find() is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
