using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record: callers of one key take
/// turns in this process; find by key (a record found is the success) -> else write -> on a refusal or a
/// transport failure find again and answer with what the provider holds. No marker outlives the request.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Waiters;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
                _turns[key] = turn = new Turn();
            turn.Waiters++;
        }

        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is SdkConnectionException
                                           || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
                {
                    // A dropped call leaves the outcome unknown: the provider may still be finishing the write,
                    // so look a few times before concluding that nothing landed.
                    var looks = ex is SdkConnectionException ? 4 : 1;
                    for (var i = 0; i < looks; i++)
                    {
                        if (i > 0) await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        if (await find(ct) is { } landed) return landed;
                    }
                    throw;
                }
            }
            finally
            {
                turn.Gate.Release();
            }
        }
        finally
        {
            lock (_turns)
            {
                if (--turn.Waiters == 0) _turns.Remove(key);
            }
        }
    }
}
