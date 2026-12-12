using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record, by a key derived from
/// what the request is for. Callers of one key take turns inside this process; the provider's record
/// settles everything else (other instances, restarts, dropped connections). Nothing is persisted, so
/// nothing can go stale and turn a later legitimate attempt away.
/// Registered as a singleton.
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Holders;
    }

    /// <summary>
    /// find → (found: done) → write → on a refusal, a transport failure, a timeout or an unreadable success
    /// body: find again and answer with what the provider holds; the original error stands only when that
    /// find comes back empty.
    /// </summary>
    /// <param name="key">The turn key (the provider-side reference the write carries).</param>
    /// <param name="find">Looks the record up by the key; returns null when the provider has none.</param>
    /// <param name="write">Creates the record carrying the key.</param>
    /// <param name="cancellationToken">The call budget — never the caller's abort token, so a hang-up does not cut a write mid-flight.</param>
    public async Task<(T Value, bool Created)> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, turn);
            throw;
        }

        try
        {
            if (await find(cancellationToken) is { } existing)
                return (existing, false);

            try
            {
                return (await write(cancellationToken), true);
            }
            catch (Exception ex) when (IsAmbiguousOrRefused(ex))
            {
                // Exists / taken / in progress, or the write may have landed before the connection died.
                if (await find(cancellationToken) is { } landed)
                    return (landed, false);
                throw;
            }
        }
        finally
        {
            turn.Gate.Release();
            Leave(key, turn);
        }
    }

    // Turns are reference-counted so the map only holds keys with a caller in flight.
    private Turn Acquire(string key)
    {
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var turn))
            {
                turn = new Turn();
                _turns[key] = turn;
            }
            turn.Holders++;
            return turn;
        }
    }

    private void Leave(string key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Holders == 0)
                _turns.Remove(key);
        }
    }

    private static bool IsAmbiguousOrRefused(Exception ex) => ex switch
    {
        // Transport failure or per-attempt timeout (SdkTimeoutException derives from SdkConnectionException).
        SdkConnectionException => true,
        // The provider answered 2xx but the body could not be read: the write most likely landed.
        ResponseDeserializationException => true,
        // A 4xx refusal can mean "already exists / reference taken".
        ApiException { StatusCode: var status } when (int)status >= 400 && (int)status < 500 => true,
        _ => false,
    };
}
