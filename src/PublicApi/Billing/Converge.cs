using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeated, concurrent and interrupted writes against the provider's own record.
/// Callers of one key take turns inside this process; each turn finds the record by the key first (a record found
/// is the success), else writes, and on a refusal / transport failure / unreadable answer finds again and answers
/// with what the provider holds. Nothing is persisted that could go stale: the turn dies with the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<Converge> _logger;

    public Converge(ILogger<Converge> logger)
    {
        _logger = logger;
    }

    public async Task<ConvergeResult<T>> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> isAmbiguousOrRefused,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } done)
                    return new ConvergeResult<T>(done, ConvergeOutcome.FoundExisting);

                try
                {
                    return new ConvergeResult<T>(await write(cancellationToken), ConvergeOutcome.Written);
                }
                catch (Exception ex) when (isAmbiguousOrRefused(ex))
                {
                    // Exists, taken, in progress, or it landed before the connection died: the provider decides.
                    // Only the key's kind is logged: keys can carry the shopper's customer reference.
                    _logger.LogWarning("Write for {KeyKind} was refused or its outcome is unknown ({Failure}, HTTP {Status}); re-reading the provider's record",
                        key.Split(':')[0], ex.GetType().Name, (ex as ApiException)?.StatusCode is { } status ? (int)status : null);
                    // When the write died because the budget ran out, the re-find still gets a short window.
                    using var reFindWindow = cancellationToken.IsCancellationRequested ? new CancellationTokenSource(ReFindWindow) : null;
                    T? landed = null;
                    try
                    {
                        landed = await find(reFindWindow?.Token ?? cancellationToken);
                    }
                    catch (Exception findFailure) when (findFailure is not OperationCanceledException || reFindWindow is not null)
                    {
                        // The re-find could not settle it either; the write's own failure is the answer.
                    }

                    if (landed is not null)
                        return new ConvergeResult<T>(landed, ConvergeOutcome.Reconciled);
                    _logger.LogWarning("Re-read for {KeyKind} found no record; the write's failure stands", key.Split(':')[0]);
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
            Release(key, turn);
        }
    }

    private static readonly TimeSpan ReFindWindow = TimeSpan.FromSeconds(15);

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
                _turns.TryRemove(new System.Collections.Generic.KeyValuePair<string, Turn>(key, turn));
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

public enum ConvergeOutcome
{
    /// <summary>The provider already held the record before this request wrote anything.</summary>
    FoundExisting,
    /// <summary>This request's write created/changed the record.</summary>
    Written,
    /// <summary>The write was refused or its outcome was unknown, and the re-find found the record.</summary>
    Reconciled,
}

public sealed record ConvergeResult<T>(T Value, ConvergeOutcome Outcome);
