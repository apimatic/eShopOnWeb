using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(string buyerId, IReadOnlyList<Payments.OrderItemInput> items,
        Address? shippingAddress, CancellationToken cancellationToken = default);

    Task<Payments.OrderPaymentView> PayOrderAsync(string buyerId, int orderId, Payments.PayOrderInput input,
        CancellationToken cancellationToken = default);

    Task<Payments.OrderPaymentView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Payments.OrderPaymentView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<Payments.RefundResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount,
        string idempotencyKey, string? note, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Payments.OrderPaymentView>> GetMyOrdersAsync(string buyerId,
        CancellationToken cancellationToken = default);

    Task<Payments.SavedPaymentMethodView> SavePaymentMethodAsync(string ownerId, Payments.CardInput card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Payments.SavedPaymentMethodView>> GetPaymentMethodsAsync(string ownerId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<Payments.ReconciliationReport> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
