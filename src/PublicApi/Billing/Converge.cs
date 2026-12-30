using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a write that can arrive twice (double click, client retry, two tabs, a dropped connection, a
/// restart mid-call) against the provider's own record, keyed by what the request is FOR:
/// callers of one key take turns inside this process → <b>find</b> (a record found is the success) →
/// else <b>write</b> → on a refusal, transport failure or timeout, <b>find</b> again and answer with what
/// the provider holds; the original error stands only when that find comes back empty.
/// Nothing is persisted: the semaphore dies with the process, so no stale claim can turn a later attempt away.
/// One instance per process (singleton).
/// </summary>
public sealed class Converge
{
    // Ref-counted so an entry lives only while some request holds or waits for that key.
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<Converge> _logger;

    public Converge(ILogger<Converge> logger) => _logger = logger;

    /// <param name="key">The intent, e.g. <c>subscribe:{user}:{plan}</c>.</param>
    /// <param name="find">Looks the record up by the key; returns null when the provider holds none.</param>
    /// <param name="write">Performs the write once.</param>
    /// <param name="isAmbiguous">Which write failures warrant a re-find (refusal, transport failure, timeout).</param>
    /// <param name="waitToken">Bounds waiting for the turn and the first find (the caller may give up here: nothing was written yet).</param>
    /// <param name="writeToken">Bounds the write — NOT tied to the caller's abort, so a hang-up never cuts a write mid-flight.</param>
    /// <param name="settleBudget">Fresh budget for the re-find after a failed write (the write's budget may be spent).</param>
    public async Task<(T Value, bool Written)> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> isAmbiguous,
        CancellationToken waitToken,
        CancellationToken writeToken,
        TimeSpan settleBudget) where T : class
    {
        var turn = Enter(key);
        try
        {
            await turn.Gate.WaitAsync(waitToken);
        }
        catch
        {
            Leave(key, turn);
            throw;
        }

        try
        {
            if (await find(waitToken) is { } existing)
            {
                _logger.LogInformation("Billing write {Key} already satisfied at the provider; settled by find", key);
                return (existing, false);
            }

            try
            {
                return (await write(writeToken), true);
            }
            catch (Exception ex) when (isAmbiguous(ex))
            {
                _logger.LogWarning(ex, "Billing write {Key} failed or its outcome is unknown; re-reading the provider record", key);
                T? landed;
                try
                {
                    using var settle = new CancellationTokenSource(settleBudget);
                    landed = await find(settle.Token);
                }
                catch (Exception findEx)
                {
                    _logger.LogError(findEx, "Re-read after billing write {Key} failed; outcome unknown", key);
                    throw new BillingException(BillingErrorKind.ProviderUnavailable,
                        "The billing provider did not confirm the outcome. It is safe to retry this request.",
                        innerException: ex);
                }

                if (landed is not null)
                {
                    _logger.LogInformation("Billing write {Key} is held by the provider; settled by find", key);
                    return (landed, false);
                }
                throw;   // a real refusal: nothing holds the key
            }
        }
        finally
        {
            turn.Gate.Release();
            Leave(key, turn);
        }
    }

    private Turn Enter(string key)
    {
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var turn))
            {
                turn = new Turn();
                _turns[key] = turn;
            }
            turn.Users++;
            return turn;
        }
    }

    private void Leave(string key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Users == 0)
            {
                _turns.Remove(key);
                turn.Gate.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }
}
