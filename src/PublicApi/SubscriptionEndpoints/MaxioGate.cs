using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Caps concurrent calls to the Maxio site from this process (Maxio limits concurrent requests per site).</summary>
public sealed class MaxioGate
{
    private readonly SemaphoreSlim _slots = new(4, 4);

    public async Task<T> RunAsync<T>(System.Func<Task<T>> call, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try { return await call(); }
        finally { _slots.Release(); }
    }
}
