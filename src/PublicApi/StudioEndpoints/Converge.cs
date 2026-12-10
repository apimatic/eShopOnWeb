using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settles a write against the provider's own record. Callers of one key take turns in this process;
/// find -> write -> on refusal / dropped call find again. No state outlives the request.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    private Turn Enter(string key)
    {
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var t)) _turns[key] = t = new Turn();
            t.Users++;
            return t;
        }
    }

    private void Leave(string key, Turn t)
    {
        lock (_turns)
        {
            if (--t.Users == 0) _turns.Remove(key);   // nobody waits: nothing to keep
        }
    }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = Enter(key);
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
                                           || ex is ResponseDeserializationException
                                           || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
                {
                    // exists, taken, in progress, or it landed although the connection dropped
                    if (await find(ct) is { } landed) return landed;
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
            Leave(key, turn);
        }
    }
}
