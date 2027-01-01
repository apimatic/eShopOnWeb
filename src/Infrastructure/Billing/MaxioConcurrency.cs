using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Shared across typed clients. Fixed stripes bound memory even as the user base grows.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _requests = new(4, 4);
    private long _retryAt;

    internal SemaphoreSlim ForShopper(string userId) =>
        _enrollments[(uint)StringComparer.Ordinal.GetHashCode(userId) % _enrollments.Length];

    internal async Task<T> SendAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken);
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _retryAt))
                throw new BillingException(BillingError.Busy);

            return await send();
        }
        catch (BillingException ex) when (ex.Error == BillingError.RateLimited)
        {
            Interlocked.Exchange(ref _retryAt, DateTime.UtcNow.AddMinutes(2).Ticks);
            throw;
        }
        finally
        {
            _requests.Release();
        }
    }
}
