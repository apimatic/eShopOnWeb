using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPaymentService
{
    Task<OrderWithPayment> CreateOrderAsync(string ownerId, IReadOnlyList<OrderItemInput> items, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken = default);
    Task<Payment> PayOrderAsync(string ownerId, int orderId, PaymentCardInput? card, int? paymentMethodId, CancellationToken cancellationToken = default);
    Task<Payment> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<Payment> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<PaymentRefund> RefundOrderAsync(string ownerId, int orderId, decimal? amount, string idempotencyKey, string? note, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderWithPayment>> GetOrdersAsync(string ownerId, CancellationToken cancellationToken = default);
    Task<PaymentMethod> SavePaymentMethodAsync(string ownerId, PaymentCardInput card, string? alias, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
