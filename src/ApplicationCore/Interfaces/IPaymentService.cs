using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemRequestData> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardDetails? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<Order> FulfillOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default);

    Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default);

    Task<List<Order>> GetOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default);

    Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        CardDetails card,
        CancellationToken cancellationToken = default);

    Task<List<PaymentMethod>> GetPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
