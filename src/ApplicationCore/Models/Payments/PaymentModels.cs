using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

public class PaymentOperationResult<T>
{
    public bool Success { get; init; }
    public T? Value { get; init; }
    public int StatusCode { get; init; } = 200;
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }

    public static PaymentOperationResult<T> Ok(T value, int statusCode = 200) =>
        new() { Success = true, Value = value, StatusCode = statusCode };

    public static PaymentOperationResult<T> Fail(int statusCode, string error, string? errorCode = null) =>
        new() { Success = false, StatusCode = statusCode, Error = error, ErrorCode = errorCode };
}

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

public class PlaceOrderCommand
{
    public string BuyerId { get; set; } = string.Empty;
    public List<PlaceOrderItemInput> Items { get; set; } = new();
    public ShippingAddressInput? ShippingAddress { get; set; }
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

public class CardInput
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public class PayOrderCommand
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public int? PaymentMethodId { get; set; }
    public CardInput? Card { get; set; }
}

public class RefundOrderCommand
{
    public int OrderId { get; set; }
    public string CallerId { get; set; } = string.Empty;
    public bool IsAdministrator { get; set; }
    public decimal? Amount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
}

public class PaymentSummary
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    [JsonPropertyName("paypalCaptureId")]
    public string? PayPalCaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? Fee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? NetProceeds { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<RefundSummary> Refunds { get; set; } = new();
}

public class OrderSummary
{
    public int OrderId { get; set; }
    public int Id { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public List<OrderItemSummary> Items { get; set; } = new();
    public PaymentSummary? Payment { get; set; }
}

public class OrderItemSummary
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}

public class PaymentMethodSummary
{
    public int PaymentMethodId { get; set; }
    public int Id { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class RefundSummary
{
    public int RefundId { get; set; }
    public int OrderId { get; set; }
    [JsonPropertyName("paypalRefundId")]
    public string? PayPalRefundId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
}

public class PayPalTransactionRecord
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? TransactionDate { get; set; }
    public string? UpdatedDate { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? Fee { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? PayerEmail { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
}

public class EshopPaymentRecord
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    [JsonPropertyName("paypalCaptureId")]
    public string? PayPalCaptureId { get; set; }
    public bool Matched { get; set; }
    public List<string> MatchedPayPalTransactionIds { get; set; } = new();
}

public class ReconciliationReport
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public List<PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    public List<PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = new();
    public List<EshopPaymentRecord> EshopOrders { get; set; } = new();
    public List<EshopPaymentRecord> UnmatchedEshopOrders { get; set; } = new();
}


