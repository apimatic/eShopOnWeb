using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated or interrupted write against the provider's own record, keyed on what the request is
/// for (never a fresh id). Callers of one key take turns inside this process; then: find by the key — a
/// record found is the success — else write; if the write is refused or its outcome is unknown (transport
/// failure, timeout, unreadable answer), find again and answer with what the provider holds. Nothing is
/// stored that could outlive the request: the per-key gate is dropped as soon as nobody waits on it.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Holders;
    }

    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ILogger<Converge> _logger;

    public Converge(ILogger<Converge> logger)
    {
        _logger = logger;
    }

    public async Task<T> Once<T>(string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Enter(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } done)
                {
                    _logger.LogInformation("Converge {Operation}: already done at the provider; no write sent.", OperationOf(key));
                    return done;
                }

                try
                {
                    return await write(cancellationToken);
                }
                catch (Exception ex) when (ex is SdkConnectionException or ApiException)
                {
                    // Refused (exists / taken / already done), dropped after sending, or unreadable:
                    // the provider's record decides.
                    if (await find(cancellationToken) is { } landed)
                    {
                        _logger.LogWarning("Converge {Operation}: write ended with {Failure}, but the provider holds the record; answering success.",
                            OperationOf(key), ex.GetType().Name);
                        return landed;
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
            Leave(key, turn);
        }
    }

    /// <summary>Keys can carry a customer reference (personal data); logs get only the operation part.</summary>
    private static string OperationOf(string key)
    {
        var colon = key.IndexOf(':');
        return colon < 0 ? key : key[..colon];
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
            turn.Holders++;
            return turn;
        }
    }

    private void Leave(string key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
            }
        }
    }
}
