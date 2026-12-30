using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Caps the number of concurrent HTTP requests this process sends to Maxio (Maxio limits concurrent
/// requests per site and answers 429 beyond it). Waiting honours the call's cancellation token, so the
/// endpoint's total budget still bounds the wait.
/// </summary>
public sealed class ConcurrencyLimitingHandler : DelegatingHandler
{
    private readonly SemaphoreSlim _slots;

    public ConcurrencyLimitingHandler(SemaphoreSlim slots)
    {
        _slots = slots;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _slots.Release();
        }
    }
}
