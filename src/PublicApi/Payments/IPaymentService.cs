using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPaymentService
{
    Task<PlaceOrderResponse> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken cancellationToken);
    Task<OrderPaymentResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken);
    Task<OrderPaymentResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<OrderPaymentResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundOrderResponse> RefundOrderAsync(string buyerId, int orderId, RefundOrderRequest request, string? headerIdempotencyKey, CancellationToken cancellationToken);
    Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
    Task<ReconciliationResponse> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
    Task<SavePaymentMethodResponse> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken);
    Task<PaymentMethodsResponse> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken);
    Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}

public sealed class OrderLockProvider
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> AcquireAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _disposed;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _semaphore.Release();
        }
    }
}
