using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The outcome of <see cref="Converge.Once{T}"/>: the provider's record and whether this call wrote it.</summary>
public readonly record struct Converged<T>(T Value, bool Created);

/// <summary>
/// Thrown by a write delegate when Maxio answered 2xx but the record it returned cannot be confirmed
/// (missing envelope, missing id, foreign key). The write may have landed, so it is settled by a re-find.
/// </summary>
public sealed class UnconfirmedWriteException : Exception
{
    public UnconfirmedWriteException(string message) : base(message)
    {
    }
}

/// <summary>
/// Settles one intent — "this user's customer", "this user's subscription to this plan" — against the
/// provider's own record. Callers of one key take turns inside this process; then <c>find</c> by the key
/// (a record found is the success), else <c>write</c>; on a refusal, a transport failure, a timeout or an
/// unreadable reply, <c>find</c> again and answer with what the provider holds. The error stands only when
/// that second find comes back empty.
///
/// Nothing is persisted: the per-key gate is released and removed when its last caller leaves, so a
/// dropped connection or a restart leaves nothing behind that could turn the next attempt away.
/// Registered as a singleton.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<Converge> _logger;

    public Converge(ILogger<Converge> logger)
    {
        _logger = logger;
    }

    public async Task<Converged<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
            {
                turn = new Turn();
                _turns[key] = turn;
            }
            turn.Users++;
        }

        try
        {
            await turn.Gate.WaitAsync(cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } done)
                {
                    return new Converged<T>(done, Created: false);
                }

                try
                {
                    return new Converged<T>(await write(cancellationToken), Created: true);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    // The provider refused, did not answer, or answered unreadably. It may already hold
                    // the record (an earlier request, another tab, a call that landed before the socket
                    // died). Its record is the only arbiter.
                    _logger.LogWarning("Write for {ConvergeKind} failed with {FailureType}; re-reading provider state before reporting.",
                        KindOf(key), ex.GetType().Name);

                    if (await find(cancellationToken) is { } landed)
                    {
                        _logger.LogInformation("Write for {ConvergeKind} converged on the existing provider record.", KindOf(key));
                        return new Converged<T>(landed, Created: false);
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
                if (--turn.Users == 0)
                {
                    _turns.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Failures after which the write may have landed or the provider may hold the key already:
    /// any answer from the server (refusal, error status, unreadable body), no usable answer at all
    /// (connection failure, per-attempt timeout), or a 2xx we could not confirm. Caller cancellation
    /// and our own credential faults are not ambiguous.
    /// </summary>
    private static bool IsAmbiguous(Exception ex) =>
        ex is ApiException or SdkConnectionException or UnconfirmedWriteException;

    // Keys look like "customer:<ref>" / "subscription:<ref>:<plan>"; log only the kind, not the key.
    private static string KindOf(string key)
    {
        var colon = key.IndexOf(':');
        return colon > 0 ? key[..colon] : "write";
    }
}
