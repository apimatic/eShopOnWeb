using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IOrderPaymentService
{
    Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        Address? shippingAddress,
        CancellationToken cancellationToken);

    Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken);

    Task<OrderFulfilmentResult> FulfilOrderAsync(
        int orderId,
        CancellationToken cancellationToken);

    Task<Order> CancelOrderAsync(
        int orderId,
        CancellationToken cancellationToken);

    Task<RefundOperationResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Order>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderRefund>> GetRefundsAsync(
        IReadOnlyCollection<int> orderIds,
        CancellationToken cancellationToken);

    Task<PaymentMethod> SavePaymentMethodAsync(
        string buyerId,
        PayPalCardDetails card,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken);

    Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken);

    Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);
}
