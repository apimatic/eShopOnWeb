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
    Task<Order> CreateOrderAsync(string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundOutcome> RefundOrderAsync(string actorId,
        bool isAdmin,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);

    Task<PaymentMethod> SavePaymentMethodAsync(string ownerId,
        CardDetails card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentMethod>> ListPaymentMethodsAsync(string ownerId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default);
}
