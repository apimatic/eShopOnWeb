using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Services;

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderDto
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public string? PayPalOrderId { get; set; }
    public string? PayPalInvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? Fee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? NetProceeds { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundableAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderListResponse : BaseResponse
{
    public OrderListResponse() { }
    public OrderListResponse(Guid correlationId) : base(correlationId) { }
    public List<OrderDto> Orders { get; set; } = new();
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class SavePaymentMethodResponse : BaseResponse
{
    public SavePaymentMethodResponse() { }
    public SavePaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse() { }
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse() { }
    public RefundOrderResponse(Guid correlationId) : base(correlationId) { }
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public bool IdempotentReplay { get; set; }
}

public class PayPalTransactionDto
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal? Fee { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = "UnmatchedPayPal";
}

public class MatchedOrderReconciliationDto
{
    public int OrderId { get; set; }
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public List<PayPalTransactionDto> Transactions { get; set; } = new();
}

public class UnmatchedEshopOrderDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalInvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
}

public class ReconciliationSummaryDto
{
    public int PayPalTransactionCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int UnmatchedPayPalTransactionCount { get; set; }
    public int MatchedOrderCount { get; set; }
    public int UnmatchedEshopOrderCount { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse() { }
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionDto> PayPalTransactions { get; set; } = new();
    public List<MatchedOrderReconciliationDto> Matched { get; set; } = new();
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<UnmatchedEshopOrderDto> UnmatchedEshopOrders { get; set; } = new();
    public ReconciliationSummaryDto Summary { get; set; } = new();
}
