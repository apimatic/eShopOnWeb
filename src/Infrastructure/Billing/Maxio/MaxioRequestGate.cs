using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Caps how many requests this process has in flight to Maxio at once (<see cref="MaxioSettings.MaxConcurrentRequests"/>).
/// One instance per process (singleton).
/// </summary>
public sealed class MaxioRequestGate : IDisposable
{
    private readonly SemaphoreSlim _slots;

    public MaxioRequestGate(IOptions<MaxioSettings> settings)
    {
        var max = Math.Max(1, settings.Value.MaxConcurrentRequests);
        _slots = new SemaphoreSlim(max, max);
    }

    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();
}
