using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PlaceOrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardPaymentInput
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public BillingAddressInput BillingAddress { get; set; } = new();
}

public class PlaceOrderLineResult
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public class PlaceOrderResult
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";
    public string Status { get; set; } = "AwaitingPayment";
    public string PaymentStatus { get; set; } = "AwaitingPayment";
    public string FulfilmentStatus { get; set; } = "NotFulfilled";
    public List<PlaceOrderLineResult> Items { get; set; } = new();
}

public class PayOrderResult
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal Amount { get; set; }
    public decimal AuthorizedAmount { get; set; }
    public string Currency { get; set; } = "USD";
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public bool IdempotentReplay { get; set; }
}

public class FulfilOrderResult
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string CaptureId { get; set; } = string.Empty;
    public string CaptureStatus { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string Currency { get; set; } = "USD";
    public bool WasReauthorized { get; set; }
    public bool IdempotentReplay { get; set; }
}

public class CancelOrderResult
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public bool Released { get; set; } = true;
    public bool IdempotentReplay { get; set; }
}

public class RefundOrderResult
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "USD";
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public bool IdempotentReplay { get; set; }
}

public class RefundSummaryDto
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "USD";
    public string Status { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentSummaryDto
{
    public string Currency { get; set; } = "USD";
    public decimal Amount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public List<RefundSummaryDto> Refunds { get; set; } = new();
}

public class OrderSummaryDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public DateTimeOffset? FulfilledAt { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<RefundSummaryDto> Refunds { get; set; } = new();
    public PaymentSummaryDto? Payment { get; set; }
    public List<PlaceOrderLineResult> Items { get; set; } = new();
}

public class SavedCardDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PayPalTransactionDto
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedTransactionIds { get; set; } = new();
    public bool Matched { get; set; }
}

public class ReconciliationResult
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public int PaypalTransactionCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public List<PayPalTransactionDto> PaypalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> Orders { get; set; } = new();
    public List<PayPalTransactionDto> PaypalOnly { get; set; } = new();
    public List<ReconciliationOrderDto> EshopOnly { get; set; } = new();
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions => PaypalOnly;
    public List<ReconciliationOrderDto> UnmatchedOrders => EshopOnly;
}
