using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Serializes billing operations for the same key (the eShopOnWeb user id).
/// A fixed set of stripes avoids the unbounded growth of a per-key semaphore dictionary.
/// </summary>
public interface IKeyedAsyncLock
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken);
}

public sealed class StripedAsyncLock : IKeyedAsyncLock
{
    private const int StripeCount = 64;
    private readonly SemaphoreSlim[] _stripes;

    public StripedAsyncLock()
    {
        _stripes = new SemaphoreSlim[StripeCount];
        for (var i = 0; i < _stripes.Length; i++)
        {
            _stripes[i] = new SemaphoreSlim(1, 1);
        }
    }

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var index = (int)((uint)key.GetHashCode() % StripeCount);
        var stripe = _stripes[index];
        await stripe.WaitAsync(cancellationToken);
        return new Releaser(stripe);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _released;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            _semaphore.Release();
        }
    }
}