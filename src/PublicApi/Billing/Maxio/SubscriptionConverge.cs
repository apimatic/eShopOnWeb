using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Makes a provider write converge on a business key: find → write → (on refusal or unknown outcome) find
/// again. Callers of one key take turns inside this process; the provider's own record settles everything
/// else (other instances, restarts, dropped connections). Nothing is stored that could outlive a request.
/// </summary>
public sealed class SubscriptionConverge
{
    // One turn per key while anyone holds or awaits it; removed when the last user leaves, so the map stays small.
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<SubscriptionConverge> _logger;

    public SubscriptionConverge(ILogger<SubscriptionConverge> logger)
    {
        _logger = logger;
    }

    /// <param name="key">What the request is for (user + thing asked for); also what the provider holds.</param>
    /// <param name="find">Looks the record up by <paramref name="key"/>; null when the provider has none.</param>
    /// <param name="write">Creates the record carrying <paramref name="key"/>.</param>
    /// <param name="refind">The lookup used to settle a failed write; defaults to <paramref name="find"/>.</param>
    /// <param name="settleTimeout">Budget for the settling lookup, which runs even if <paramref name="cancellationToken"/> has expired.</param>
    public async Task<ConvergeResult<T>> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>>? refind,
        TimeSpan settleTimeout,
        CancellationToken cancellationToken)
        where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, turn);
            throw;
        }

        try
        {
            if (await find(cancellationToken).ConfigureAwait(false) is { } existing)
            {
                return new ConvergeResult<T>(existing, Created: false);
            }

            try
            {
                return new ConvergeResult<T>(await write(cancellationToken).ConfigureAwait(false), Created: true);
            }
            catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex, cancellationToken))
            {
                // Exists / taken / in progress, or the write may have landed before the failure: the provider decides.
                _logger.LogWarning(ex, "Write for key {ConvergeKey} failed ({Failure}); re-reading provider state", key, ex.GetType().Name);
                using var settle = new CancellationTokenSource(settleTimeout);
                if (await (refind ?? find)(settle.Token).ConfigureAwait(false) is { } landed)
                {
                    _logger.LogInformation("Write for key {ConvergeKey} is settled: the provider holds the record", key);
                    return new ConvergeResult<T>(landed, Created: false);
                }

                throw; // A real refusal (or a write that did not land): nothing holds the key.
            }
        }
        finally
        {
            turn.Gate.Release();
            Leave(key, turn);
        }
    }

    private Turn Acquire(string key)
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
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private static bool IsRefusalOrUnknownOutcome(Exception ex, CancellationToken budget) => ex switch
    {
        SdkConnectionException => true,          // dropped, unreachable or timed out (SdkTimeoutException): unknown outcome
        ApiException => true,                    // any status (4xx refusal, 5xx unknown) and unreadable bodies
        UnknownWriteOutcomeException => true,    // a 2xx that did not carry the record
        OperationCanceledException => budget.IsCancellationRequested, // our own budget expired mid-write: unknown outcome
        _ => false,
    };
}

public sealed record ConvergeResult<T>(T Value, bool Created);

/// <summary>A write was answered without the record it should return, so its outcome is unknown.</summary>
public sealed class UnknownWriteOutcomeException : Exception
{
    public UnknownWriteOutcomeException(string message) : base(message)
    {
    }
}
