using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPaymentService
{
    Task<OrderResponse> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken);
    Task<OrderResponse> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken);
    Task<OrderResponse> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<OrderResponse> CancelOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundResponse> RefundOrderAsync(string buyerId, int orderId, RefundOrderRequest request, string? headerIdempotencyKey, CancellationToken cancellationToken);
    Task<MyOrdersResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
    Task<ReconciliationResponse> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
    Task<PaymentMethodResponse> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken);
    Task<PaymentMethodsResponse> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken);
    Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}
