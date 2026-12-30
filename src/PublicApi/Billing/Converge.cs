using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record, keyed on what the
/// request is for (the user and the thing they asked for):
/// callers of one key take turns inside this process → <b>find</b> (a record found is the success) →
/// else <b>write</b> → on a refusal, a transport failure, an unreadable response or a timeout, <b>find</b>
/// again and answer with what the provider holds; the original error stands only when that find is empty.
/// Nothing is persisted: the per-key turn lives only while callers hold it, so a crash or restart leaves
/// nothing behind that could turn a later attempt away.
/// </summary>
public sealed class Converge
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<Converge> _logger;

    public Converge(ILogger<Converge> logger) => _logger = logger;

    /// <summary>Budget for the re-find that runs after a write whose own budget ran out.</summary>
    public TimeSpan RefindBudget { get; init; } = TimeSpan.FromSeconds(15);

    /// <param name="key">What the request is for — never a fresh id, never the whole payload.</param>
    /// <param name="find">Returns the provider's record for <paramref name="key"/>, or null when there is none.</param>
    /// <param name="write">Performs the write; runs only when <paramref name="find"/> came back empty.</param>
    /// <param name="ct">The call budget. Pass a budget token, not the HTTP caller's abort token, so a hang-up
    /// never cuts a write the provider is already carrying out.</param>
    public async Task<ConvergeResult<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken ct) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } existing)
                {
                    _logger.LogInformation("Billing write {Key} already satisfied at the provider; returning the existing record", key);
                    return new ConvergeResult<T>(existing, Created: false);
                }

                try
                {
                    var written = await write(ct);
                    return new ConvergeResult<T>(written, Created: true);
                }
                catch (Exception ex) when (IsAmbiguousOrRefused(ex, ct))
                {
                    _logger.LogWarning(ex, "Billing write {Key} was refused or its outcome is unknown ({Reason}); re-reading provider state", key, ex.GetType().Name);

                    // The budget may be what ended the write; give the re-find a budget of its own.
                    using var refind = new CancellationTokenSource(RefindBudget);
                    if (await find(refind.Token) is { } landed)
                    {
                        _logger.LogInformation("Billing write {Key} is held by the provider after re-read; answering success", key);
                        return new ConvergeResult<T>(landed, Created: false);
                    }

                    throw;
                }
            }
            finally
            {
                turn.Semaphore.Release();
            }
        }
        finally
        {
            Release(key, turn);
        }
    }

    // ApiException covers provider refusals (4xx: exists / taken / in progress), provider 5xx and an
    // unreadable body (ResponseDeserializationException) — in each the provider may hold the record.
    // SdkConnectionException (incl. SdkTimeoutException) and our own budget running out leave the
    // outcome unknown. A caller-side cancellation is not ours to swallow, but writes never get that token.
    private static bool IsAmbiguousOrRefused(Exception ex, CancellationToken budget) =>
        ex is ApiException
        || ex is SdkConnectionException
        || (ex is OperationCanceledException && budget.IsCancellationRequested);

    private Turn Acquire(string key)
    {
        lock (_gate)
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

    private void Release(string key, Turn turn)
    {
        lock (_gate)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
                turn.Semaphore.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Holders { get; set; }
    }
}

/// <param name="Value">The provider's record.</param>
/// <param name="Created">True when this call's write produced it; false when it already existed or landed earlier.</param>
public sealed record ConvergeResult<T>(T Value, bool Created);
