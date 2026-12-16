using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardDetailsInput? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? noteToPayer,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersByBuyerAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<PaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardDetailsInput card,
        string? alias,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);

    Task<ReconciliationResult> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
