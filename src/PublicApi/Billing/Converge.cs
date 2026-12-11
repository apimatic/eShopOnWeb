using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum ConvergeOutcome
{
    /// <summary>The provider already held the record before this call wrote anything.</summary>
    Found,
    /// <summary>This call's write created the record.</summary>
    Created,
    /// <summary>The write failed or its outcome was unknown, and the re-find showed the record exists.</summary>
    FoundAfterFailure,
}

public readonly record struct Converged<T>(T Value, ConvergeOutcome Outcome);

/// <summary>
/// Settles a write against the provider's own record, by a key taken from what the request is for.
/// Callers of one key take turns inside this process (a per-key gate that lives only as long as someone
/// holds or waits on it); then: find by key → a record found is the success → else write → on any failure
/// of the write (refusal, transport failure, timeout, unreadable answer) find again and answer with what the
/// provider holds. The error stands only when that re-find comes back empty.
/// Nothing is persisted, so no claim or marker can outlive a request or a restart.
/// Register as a singleton.
/// </summary>
public sealed class Converge
{
    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);
    private readonly TimeSpan _settleTimeout;

    public Converge() : this(TimeSpan.FromSeconds(15))
    {
    }

    /// <param name="settleTimeout">
    /// Bound for the re-find after a failed write. It runs on its own token so that a write which died
    /// because the call budget ran out can still be settled.
    /// </param>
    public Converge(TimeSpan settleTimeout) => _settleTimeout = settleTimeout;

    public async Task<Converged<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var gate = Acquire(key);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await find(cancellationToken).ConfigureAwait(false) is { } done)
                {
                    return new Converged<T>(done, ConvergeOutcome.Found);
                }

                try
                {
                    return new Converged<T>(await write(cancellationToken).ConfigureAwait(false), ConvergeOutcome.Created);
                }
                catch (Exception writeFailure)
                {
                    // The write may have landed (dropped connection, timeout, budget expiry, unreadable 2xx),
                    // or the provider refused it because the key is already taken. Ask the provider.
                    T? landed;
                    try
                    {
                        using var settle = new CancellationTokenSource(_settleTimeout);
                        landed = await find(settle.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The re-find failed too: the write's own failure is the more informative one.
                        ExceptionDispatchInfo.Capture(writeFailure).Throw();
                        throw; // unreachable
                    }

                    if (landed is not null)
                    {
                        return new Converged<T>(landed, ConvergeOutcome.FoundAfterFailure);
                    }

                    ExceptionDispatchInfo.Capture(writeFailure).Throw();
                    throw; // unreachable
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

            gate.RefCount++;
            return gate;
        }
    }

    private void Release(string key, Gate gate)
    {
        lock (_gates)
        {
            if (--gate.RefCount == 0)
            {
                _gates.Remove(key);
                gate.Semaphore.Dispose();
            }
        }
    }
}
