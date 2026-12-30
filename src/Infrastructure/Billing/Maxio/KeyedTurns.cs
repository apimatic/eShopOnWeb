using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Serializes concurrent work that shares a key (e.g. two clicks of "Subscribe" by the same shopper) on a fixed set
/// of lock stripes chosen by the key's hash. Nothing is allocated per user or per key, so nothing is ever left behind.
/// Scope: one process. Across instances the read-first / reconcile-after logic of the billing service still applies.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> TakeAsync<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_stripes.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
