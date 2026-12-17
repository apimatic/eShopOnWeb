using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IOrderPaymentService
{
    Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderInput input,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<PaymentRefund> RefundOrderAsync(
        int orderId,
        string? buyerId,
        string idempotencyKey,
        decimal? amount,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<Order> GetOrderAsync(int orderId, string? buyerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentRefund>> GetRefundsAsync(int orderId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
