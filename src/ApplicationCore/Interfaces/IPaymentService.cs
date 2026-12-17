using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(
        string buyerId,
        IReadOnlyCollection<OrderItemInput> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string buyerId,
        int orderId,
        CardInput? card,
        string? savedPaymentMethodId,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<(Order Order, Refund Refund, bool Created)> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);

    Task<SavedPaymentMethod> SavePaymentMethodAsync(
        string ownerId,
        CardInput card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedPaymentMethod>> GetPaymentMethodsAsync(
        string ownerId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(
        string ownerId,
        string paymentMethodId,
        CancellationToken cancellationToken = default);

    string Currency { get; }
}
