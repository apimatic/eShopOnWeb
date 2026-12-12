using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settles a write that can be requested more than once (double-click, two tabs, a caller's retry, a
/// dropped connection, a restart mid-call) against the provider's own record, found by a key derived from
/// what the request is for:
/// <list type="number">
/// <item>callers of one key take turns inside this process;</item>
/// <item><b>find</b> by the key — a record found is the success;</item>
/// <item>else <b>write</b>;</item>
/// <item>if the write is refused, fails in transport or times out, <b>find</b> again and answer with what the
/// provider holds; the original error stands only when that find comes back empty.</item>
/// </list>
/// Nothing is stored that could outlive the request: the per-key gate is removed as soon as no caller
/// holds or awaits it, and the provider's record is the only state a repeat is settled against.
/// One instance per application (singleton).
/// </summary>
public sealed class Converge
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    public async Task<T> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Enter(key);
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
            {
                return existing; // done before: that is the success
            }

            try
            {
                // The write deliberately gets no caller token: a caller hanging up must not cut a write the
                // provider may already be carrying out. Its own budget bounds it.
                return await write();
            }
            catch (Exception writeFailure) when (IsUnsettled(writeFailure))
            {
                T? landed;
                try
                {
                    landed = await find(cancellationToken);
                }
                catch (Exception findFailure) when (findFailure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    throw new MaxioOutcomeUnknownException(
                        "The write's outcome could not be confirmed with the provider.",
                        new AggregateException(writeFailure, findFailure));
                }

                if (landed is not null)
                {
                    return landed; // it exists, was taken by a concurrent request, or it landed before the failure
                }

                throw; // a real refusal: nothing holds the key
            }
        }
        finally
        {
            turn.Gate.Release();
            Leave(key, turn);
        }
    }

    /// <summary>
    /// Failures after which the provider may hold the record anyway: any provider answer (a refusal such
    /// as "reference already taken", or an error after acting), a transport failure or timeout, a response
    /// that could not be read, or our own call budget expiring. Not a missing credential (nothing was sent).
    /// </summary>
    private static bool IsUnsettled(Exception ex) =>
        ex is ApiException or SdkConnectionException or MaxioOutcomeUnknownException;

    private Turn Enter(string key)
    {
        lock (_sync)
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
        lock (_sync)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
                turn.Gate.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Holders { get; set; }
    }
}

/// <summary>
/// A Maxio call whose result cannot be established: its time budget ran out, its successful answer was
/// unreadable, or the re-read after a failed write failed too. Infrastructure-internal; translated to
/// <see cref="ApplicationCore.Exceptions.BillingFailureKind.OutcomeUnknown"/> / <c>Unavailable</c> at the service boundary.
/// </summary>
public sealed class MaxioOutcomeUnknownException : Exception
{
    public MaxioOutcomeUnknownException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
