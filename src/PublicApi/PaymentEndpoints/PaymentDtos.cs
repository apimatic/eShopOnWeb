using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderItemRequest
{
    public int? CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    public string? Zip { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
}

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
}

public class CardPaymentRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public int? ExpirationMonth { get; set; }
    public int? ExpirationYear { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? CardId { get; set; }
    public CardPaymentRequest? Card { get; set; }
    public CardPaymentRequest? CardDetails { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public int? ExpirationMonth { get; set; }
    public int? ExpirationYear { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Idempotency_Key { get; set; }
    public string? Key { get; set; }
    public string? Note { get; set; }
    public string? Reason { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardPaymentRequest? Card { get; set; }
    public CardPaymentRequest? CardDetails { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public int? ExpirationMonth { get; set; }
    public int? ExpirationYear { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class CreateOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}

public class RefundDto
{
    public int PaymentRefundId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    [JsonPropertyName("paypalRefundId")]
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentStateDto
{
    public string Status { get; set; } = string.Empty;
    public string? Currency { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? ReauthorizedAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderDto : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? ReauthorizedAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public List<RefundDto> Refunds { get; set; } = new();
    public PaymentStateDto Payment { get; set; } = new();
}

public class RefundResponse : BaseResponse
{
    public string RefundId { get; set; } = string.Empty;
    [JsonPropertyName("paypalRefundId")]
    public string PayPalRefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class MyOrdersResponse : BaseResponse
{
    public List<OrderDto> Orders { get; set; } = new();
}

public class SavePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}

public class PayPalTransactionDto
{
    public string TransactionId { get; set; } = string.Empty;
    public string? TransactionStatus { get; set; }
    public string? TransactionEventCode { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string? BuyerId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class ReconciliationMatchDto
{
    public int OrderId { get; set; }
    public string TransactionId { get; set; } = string.Empty;
    public string Basis { get; set; } = string.Empty;
    public decimal? TransactionAmount { get; set; }
    public string? Currency { get; set; }
    public string? OrderStatus { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    [JsonPropertyName("paypalTransactions")]
    public List<PayPalTransactionDto> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> EshopOrders { get; set; } = new();
    public List<ReconciliationMatchDto> Matched { get; set; } = new();
    [JsonPropertyName("onlyInPayPal")]
    public List<PayPalTransactionDto> OnlyInPayPal { get; set; } = new();
    public List<ReconciliationOrderDto> OnlyInEshop { get; set; } = new();
    [JsonPropertyName("unmatchedPayPalTransactions")]
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedEshopOrders { get; set; } = new();
}
