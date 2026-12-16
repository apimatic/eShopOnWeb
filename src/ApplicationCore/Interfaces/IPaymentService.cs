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
        Address shippingAddress,
        IReadOnlyList<OrderItemRequest> items,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        int orderId,
        string buyerId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundOperationResult> RefundOrderAsync(
        int orderId,
        string callerId,
        bool isAdministrator,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<PaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardDetails card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(
        int paymentMethodId,
        string ownerId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
