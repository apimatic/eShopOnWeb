using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IOrderPaymentService
{
    Task<OrderResult> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItemInput> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken = default);

    Task<OrderResult> PayOrderAsync(
        string buyerId,
        int orderId,
        PayPalCardDetails? card,
        int? paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
