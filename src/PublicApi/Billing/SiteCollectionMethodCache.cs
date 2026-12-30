using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Holds the payment collection method valid for the configured Maxio site's billing architecture.
/// It is read lazily on first use and cached only after a successful read; a failed read is retried by the
/// next caller. A site architecture change therefore needs a process restart. Registered as a singleton.
/// </summary>
public sealed class SiteCollectionMethodCache
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CollectionMethod? _value;

    public async Task<CollectionMethod> GetOrLoadAsync(Func<CancellationToken, Task<CollectionMethod>> load, CancellationToken ct)
    {
        if (Volatile.Read(ref _value) is { } cached) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_value is { } loaded) return loaded;
            var value = await load(ct);
            Volatile.Write(ref _value, value);
            return value;
        }
        finally
        {
            _gate.Release();
        }
    }
}
