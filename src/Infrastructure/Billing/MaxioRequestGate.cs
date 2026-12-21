using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio limits each subdomain to four concurrent API calls. All requests pass through this gate.
/// </summary>
public sealed class MaxioRequestGate
{
    private const int MaxConcurrency = 4;
    private readonly SemaphoreSlim _semaphore = new(MaxConcurrency, MaxConcurrency);

    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    public void Release() => _semaphore.Release();
}
