using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPaymentService
{
    Task<OrderResult> CreateOrderAsync(string shopperId, IReadOnlyList<OrderItemInput> items, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken = default);
    Task<OrderResult> PayOrderAsync(string shopperId, int orderId, CardDetailsInput? card, int? paymentMethodId, CancellationToken cancellationToken = default);
    Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderRefundResult> RefundOrderAsync(string shopperId, int orderId, decimal? amount, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string shopperId, CancellationToken cancellationToken = default);
    Task<SavedPaymentMethodInfo> SavePaymentMethodAsync(string shopperId, CardDetailsInput card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedPaymentMethodInfo>> GetPaymentMethodsAsync(string shopperId, CancellationToken cancellationToken = default);
    Task DeletePaymentMethodAsync(string shopperId, int paymentMethodId, CancellationToken cancellationToken = default);
    Task<ReconciliationResult> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}

public class OrderRefundResult
{
    public int RefundId { get; set; }
    public int OrderId { get; set; }
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
}
