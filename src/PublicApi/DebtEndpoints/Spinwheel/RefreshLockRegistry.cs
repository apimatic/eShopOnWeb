using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Serializes the find-or-start step of a balance refresh per Spinwheel user, within this process, so two
/// concurrent requests for the same user never both start a refresh. The lock is only held across the short
/// critical section that reads/writes the persisted active refresh id; the long poll runs outside it, so a
/// second request for the user shares the same running refresh. Registered as a singleton. The
/// <see cref="SemaphoreSlim"/> instances die with the process — no state that could go stale survives a
/// restart; the running refresh is reconciled against Spinwheel's own record via the persisted extRequestId.
/// </summary>
public sealed class RefreshLockRegistry
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    /// <summary>
    /// Runs <paramref name="criticalSection"/> under the per-user lock, so only one caller for a given user
    /// is inside it at a time.
    /// </summary>
    public async Task<T> RunExclusiveAsync<T>(string userKey, Func<Task<T>> criticalSection, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(userKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await criticalSection();
        }
        finally
        {
            gate.Release();
        }
    }
}
