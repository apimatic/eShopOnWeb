using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles one intent against the provider's own record. Callers of one key take turns inside this process;
/// find -> write -> (on a refusal or dropped connection) find again. Holds only in-flight keys.
/// </summary>
public sealed class Converge
{
    private sealed class Turn { public readonly SemaphoreSlim Gate = new(1, 1); public int Callers; }
    private const int SettleAttempts = 4;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(3);
    private readonly Dictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var held)) _turns[key] = held = new Turn();
            turn = held;
            turn.Callers++;
        }
        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try { return await write(ct); }
                catch (Exception ex) when (ex is SdkConnectionException
                                           || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                {
                    if (await find(ct) is { } landed) return landed;
                    // A dropped/timed-out write may still be in flight at the provider: give it a short, bounded
                    // window to land before reporting that nothing holds the key.
                    if (ex is SdkConnectionException)
                    {
                        for (var i = 0; i < SettleAttempts; i++)
                        {
                            await Task.Delay(SettleDelay, ct);
                            if (await find(ct) is { } settled) return settled;
                        }
                    }
                    throw;
                }
            }
            finally { turn.Gate.Release(); }
        }
        finally
        {
            lock (_turns) { if (--turn.Callers == 0) _turns.Remove(key); }
        }
    }
}
