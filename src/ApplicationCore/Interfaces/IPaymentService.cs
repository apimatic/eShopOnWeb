using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class AddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class OrderResult
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemResult> Items { get; set; } = new();
    public PaymentStateResult? Payment { get; set; }
}

public class OrderItemResult
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal => UnitPrice * Quantity;
}

public class PaymentStateResult
{
    public string Currency { get; set; } = string.Empty;
    public string PayPalOrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal AuthorizedAmount { get; set; }
    public string? PaymentMethodReference { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? VoidStatus { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public List<RefundStateResult> Refunds { get; set; } = new();
}

public class RefundStateResult
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class SavedCardResult
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class RefundResult
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
}

public class ReconciliationResult
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<ReconciliationPayPalTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> Orders { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<ReconciliationPayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
}

public class ReconciliationPayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal? FeeAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public int? MatchedOrderId { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedPayPalTransactionIds { get; set; } = new();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string PayPalTransactionId { get; set; } = string.Empty;
    public string? EventCode { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public interface IPaymentService
{
    Task<OrderResult> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderLineInput> items,
        AddressInput? shippingAddress,
        CancellationToken cancellationToken);

    Task<OrderResult> PayOrderAsync(
        string buyerId,
        int orderId,
        int? paymentMethodId,
        PayPalCardDetails? card,
        CancellationToken cancellationToken);

    Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);

    Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken);

    Task<RefundResult> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);

    Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    Task<SavedCardResult> SaveCardAsync(string buyerId, PayPalCardDetails card, CancellationToken cancellationToken);

    Task<IReadOnlyList<SavedCardResult>> ListCardsAsync(string buyerId, CancellationToken cancellationToken);

    Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}
