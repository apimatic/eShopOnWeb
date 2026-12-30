using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settles a write that can be requested more than once (double-click, caller retry, two tabs, a dropped
/// connection) against the provider's own record: callers of one key take turns in this process, a record
/// that is already there is the success, and a refusal or an unknown outcome is answered by looking again.
/// Nothing is stored that could outlive the request — the provider's record is the only state.
/// One instance per process (singleton).
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    public async Task<T> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<T?>>? findAfterFailure = null) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await find(cancellationToken).ConfigureAwait(false) is { } done)
                    return done;                                          // done before: that is the success

                try
                {
                    return await write(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
                {
                    // Exists / taken / in progress, or the write may have landed before the connection died.
                    if (await (findAfterFailure ?? find)(cancellationToken).ConfigureAwait(false) is { } landed)
                        return landed;
                    throw;                                                // a real refusal: nothing holds the key
                }
            }
            finally
            {
                turn.Gate.Release();
            }
        }
        finally
        {
            Release(key, turn);
        }
    }

    /// <summary>
    /// A provider 4xx (it refused, possibly because the record already exists) or no usable answer
    /// (connection failure / timeout — the provider may have acted).
    /// </summary>
    internal static bool IsRefusalOrUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || ex is ApiException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError };

    // Reference-counted so the dictionary does not grow with every key ever seen.
    private Turn Acquire(string key)
    {
        while (true)
        {
            var turn = _turns.GetOrAdd(key, static _ => new Turn());
            lock (turn)
            {
                if (!turn.Retired)
                {
                    turn.Users++;
                    return turn;
                }
            }
        }
    }

    private void Release(string key, Turn turn)
    {
        lock (turn)
        {
            if (--turn.Users == 0)
            {
                turn.Retired = true;
                _turns.TryRemove(new(key, turn));
            }
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users;
        public bool Retired;
    }
}
