using System;
using System.Collections.Generic;
using System.Threading;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public record OrderLineModel(int CatalogItemId, int Quantity);

public record OrderItemView(
    int CatalogItemId,
    string ProductName,
    decimal UnitPrice,
    int Quantity,
    decimal LineTotal);

public record RefundView(
    string RefundId,
    string IdempotencyKey,
    decimal Amount,
    string Currency,
    string? Status,
    DateTimeOffset CreatedAt);

public record RefundResultView(
    int OrderId,
    RefundView Refund,
    string PaymentStatus,
    decimal CapturedAmount,
    decimal TotalRefundedAmount,
    decimal RemainingRefundableAmount);

public record PaymentView(
    string Status,
    string Currency,
    decimal Amount,
    [property: JsonPropertyName("paypalOrderId")] string? PayPalOrderId,
    string? InvoiceId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationCreatedAt,
    DateTimeOffset? AuthorizationExpiresAt,
    DateTimeOffset? AuthorizedAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    [property: JsonPropertyName("paypalFee")] decimal? PayPalFee,
    decimal? NetAmount,
    DateTimeOffset? CapturedAt,
    decimal RefundedAmount,
    decimal RemainingRefundableAmount,
    DateTimeOffset? CancelledAt,
    string? CardBrand,
    string? CardLast4,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(
    int OrderId,
    string BuyerId,
    DateTimeOffset OrderDate,
    decimal Total,
    string Currency,
    string PaymentStatus,
    string FulfilmentStatus,
    [property: JsonPropertyName("paypalOrderId")] string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    [property: JsonPropertyName("paypalFee")] decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    decimal RemainingRefundableAmount,
    IReadOnlyList<RefundView> Refunds,
    IReadOnlyList<OrderItemView> Items,
    PaymentView Payment);

public record SavedCardView(
    int PaymentMethodId,
    string? Brand,
    string? Last4,
    string? Expiry,
    string? CardholderName,
    string? Alias,
    DateTimeOffset CreatedAt);

public class ReconciliationTransaction
{
    public string? TransactionId { get; set; }
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    [JsonPropertyName("paypalReferenceIdType")]
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string? MatchedOrderPaymentStatus { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public IReadOnlyList<RefundView> Refunds { get; set; } = Array.Empty<RefundView>();
    public bool Matched { get; set; }
    public int MatchedTransactionCount { get; set; }
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string? TransactionId { get; set; }
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    public string? EventCode { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    [JsonPropertyName("paypalTransactionCount")]
    public int PayPalTransactionCount { get; set; }
    public int EShopOrderCount { get; set; }
    public int MatchedCount { get; set; }
    [JsonPropertyName("paypalTransactions")]
    public List<ReconciliationTransaction> PayPalTransactions { get; set; } = new();
    [JsonPropertyName("unmatchedPaypalTransactions")]
    public List<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> Orders { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
    public List<ReconciliationMatch> Matches { get; set; } = new();
}

public interface IPaymentService
{
    Task<OrderView> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderLineModel> items,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    Task<OrderView> PayOrderAsync(
        string buyerId,
        int orderId,
        PayPalCardDetails? card,
        int? savedPaymentMethodId,
        string? savedVaultId,
        CancellationToken cancellationToken = default);

    Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundResultView> RefundOrderAsync(
        int orderId,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<SavedCardView> SavePaymentMethodAsync(
        string buyerId,
        PayPalCardDetails card,
        string? alias,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedCardView>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
