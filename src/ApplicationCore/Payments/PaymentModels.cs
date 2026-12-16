using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed class ShippingAddressModel
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class CreateOrderItemModel
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class CreateOrderCommand
{
    public string BuyerId { get; set; } = string.Empty;
    public List<CreateOrderItemModel> Items { get; set; } = new();
    public ShippingAddressModel? ShippingAddress { get; set; }
}

public sealed class PayOrderCommand
{
    public int? PaymentMethodId { get; set; }
    public PayPalCardDetails? Card { get; set; }
}

public sealed class RefundOrderCommand
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

public sealed class SaveCardCommand
{
    public PayPalCardDetails Card { get; set; } = new();
    public string? Alias { get; set; }
}

public sealed class OrderItemView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public sealed class RefundView
{
    public string RefundId { get; set; } = string.Empty;
    public int LocalRefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PaymentView
{
    public string Provider { get; set; } = "PayPal";
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? Fee => PayPalFee;
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundableAmount { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
    public string? LastError { get; set; }
}

public sealed class OrderView
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemView> Items { get; set; } = new();
    public PaymentView? Payment { get; set; }

    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? Fee => PayPalFee;
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
}

public sealed class RefundResultView
{
    public string RefundId { get; set; } = string.Empty;
    public int LocalRefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsIdempotentReplay { get; set; }
    public PaymentView? Payment { get; set; }
}

public sealed class SavedCardView
{
    public int PaymentMethodId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? Alias { get; set; }
    public string? Description { get; set; }
    public string Provider { get; set; } = "PayPal";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PayPalTransactionView
{
    public string? TransactionId { get; set; }
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    [JsonPropertyName("paypalReferenceIdType")]
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? InitiationDate { get; set; }
    public string? UpdatedDate { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? PayerEmail { get; set; }
    public string? TransactionNote { get; set; }
    public string? TransactionSubject { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
    public string? MatchReason { get; set; }
}

public sealed class UnmatchedOrderView
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionView> PayPalTransactions { get; set; } = new();
    public List<PayPalTransactionView> UnmatchedPayPalTransactions { get; set; } = new();
    public List<UnmatchedOrderView> UnmatchedEshopOrders { get; set; } = new();
    public List<UnmatchedOrderView> UnmatchedOrders { get; set; } = new();
    public int TotalPayPalTransactions { get; set; }
    public int TotalMatched { get; set; }
    public int TotalUnmatchedPayPal { get; set; }
    public int TotalUnmatchedEshopOrders { get; set; }
}
