using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeatable write against the provider's own record, by a key derived from what the request is for:
/// callers of one key take turns inside this process → <b>find</b> by the key (a record found is the success) →
/// else <b>write</b> → on a refusal, an unreadable answer, a dropped connection or a timeout, <b>find</b> again and
/// answer with what the provider holds. The error stands only when that second find comes back empty.
/// <para>
/// Nothing is persisted: the per-key gate lives only while a caller holds or waits for it, so a crash or a dropped
/// request can never leave a stale claim behind that turns the next attempt away.
/// </para>
/// </summary>
public sealed class KeyedConverger
{
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);
    private readonly ILogger<KeyedConverger> _logger;

    public KeyedConverger(ILogger<KeyedConverger> logger)
    {
        _logger = logger;
    }

    /// <param name="key">What the request is for (never a fresh id).</param>
    /// <param name="find">Looks the record up by <paramref name="key"/>; returns null when the provider has none.</param>
    /// <param name="write">Creates the record, carrying <paramref name="key"/> as its provider-side reference.</param>
    /// <param name="isAmbiguous">True for a write failure after which the record may exist anyway.</param>
    /// <param name="operation">Operation name for logs.</param>
    public async Task<(T Value, bool Created)> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> isAmbiguous,
        string operation,
        CancellationToken cancellationToken) where T : class
    {
        var gate = Acquire(key);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            try
            {
                var existing = await find(cancellationToken);
                if (existing is not null)
                    return (existing, false);

                try
                {
                    return (await write(cancellationToken), true);
                }
                catch (Exception writeFailure) when (isAmbiguous(writeFailure))
                {
                    T? landed;
                    try
                    {
                        landed = await find(cancellationToken);
                    }
                    catch (Exception findFailure)
                    {
                        _logger.LogWarning(findFailure,
                            "{Operation}: write failed and the reconciling lookup failed too; outcome unknown", operation);
                        ExceptionDispatchInfo.Capture(writeFailure).Throw();
                        throw; // unreachable
                    }

                    if (landed is null)
                        throw;

                    _logger.LogWarning(
                        "{Operation}: write reported {FailureType}, but the provider holds the record for the key; answering with it",
                        operation, writeFailure.GetType().Name);
                    return (landed, true);
                }
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            Release(key, gate);
        }
    }

    private Gate Acquire(string key)
    {
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out var gate))
            {
                gate = new Gate();
                _gates[key] = gate;
            }
            gate.Users++;
            return gate;
        }
    }

    private void Release(string key, Gate gate)
    {
        lock (_gates)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(key);
                gate.Semaphore.Dispose();
            }
        }
    }

    /// <summary>Number of keys currently held or awaited (for tests/diagnostics).</summary>
    internal int ActiveKeys
    {
        get { lock (_gates) return _gates.Count; }
    }

    private sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users;
    }
}
