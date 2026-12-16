using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(
        string userId,
        IReadOnlyList<OrderItemInput> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string userId,
        int orderId,
        PayOrderInput input,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<PaymentRefund> RefundOrderAsync(
        string userId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersForUserAsync(string userId, CancellationToken cancellationToken = default);

    Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    Task<SavedPaymentMethod> SavePaymentMethodAsync(string userId, CardDetailsInput card, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedPaymentMethod>> GetPaymentMethodsAsync(string userId, CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(string userId, int paymentMethodId, CancellationToken cancellationToken = default);
}
