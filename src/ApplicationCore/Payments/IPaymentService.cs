using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPaymentService
{
    Task<OrderView> CreateOrderAsync(string buyerId, IReadOnlyList<OrderItemRequest> items, ShippingAddressDetails? shippingAddress, CancellationToken cancellationToken = default);
    Task<OrderView> PayAsync(string buyerId, int orderId, PaymentRequest request, CancellationToken cancellationToken = default);
    Task<OrderView> FulfilAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderView> CancelAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundOperationResult> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? note, bool allowAdminAccess = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderView>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<SavedPaymentMethodView> SavePaymentMethodAsync(string ownerId, CardDetails card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedPaymentMethodView>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task DeletePaymentMethodAsync(string ownerId, string paymentMethodId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
