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
        string shopperId,
        IReadOnlyList<OrderItemRequest> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersAsync(
        string shopperId,
        CancellationToken cancellationToken = default);

    Task<Order> PayOrderAsync(
        string shopperId,
        int orderId,
        PaymentRequest payment,
        CancellationToken cancellationToken = default);

    Task<Order> FulfilOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default);

    Task<Order> CancelOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default);

    Task<PaymentRefund> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentRefund>> GetRefundsAsync(
        int orderId,
        CancellationToken cancellationToken = default);

    Task<PaymentMethod> SavePaymentMethodAsync(
        string shopperId,
        CardDetails card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(
        string shopperId,
        CancellationToken cancellationToken = default);

    Task<bool> DeletePaymentMethodAsync(
        string shopperId,
        int paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationReport> GetReconciliationAsync(
        System.DateTimeOffset from,
        System.DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
