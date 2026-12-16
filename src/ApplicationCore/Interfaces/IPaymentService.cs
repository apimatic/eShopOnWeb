using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<OrderDetails> CreateOrderAsync(string buyerId, IReadOnlyList<CreateOrderLine> items, PaymentAddress? shippingAddress, CancellationToken cancellationToken = default);
    Task<OrderDetails> PayOrderAsync(string buyerId, int orderId, PaymentCardDetails? card, int? savedPaymentMethodId, CancellationToken cancellationToken = default);
    Task<OrderDetails> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderDetails> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? reason, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderDetails>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
    Task<PaymentMethod> SavePaymentMethodAsync(string buyerId, PaymentCardDetails card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<bool> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
