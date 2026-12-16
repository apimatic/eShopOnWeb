using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PlaceOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? ItemId { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
    public int? Qty { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class PlaceOrderRequest
{
    public List<PlaceOrderItemRequest>? Items { get; set; }
    public List<PlaceOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
}

public class PlaceOrderResponse
{
    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
}

public class CardAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? State { get; set; }
    public string? AdminArea2 { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

public class CardInput
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public CardAddressInput? BillingAddress { get; set; }
}

public class CardDetailsRequest
{
    public CardInput? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public CardAddressInput? BillingAddress { get; set; }
}

public class PayOrderRequest : CardDetailsRequest
{
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
}

public class RefundOrderRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonPropertyName("idempotency_key")]
    public string? IdempotencyKeySnake { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class RefundOrderResponse
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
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

public class OrderPaymentResponse
{
    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public int? PaymentMethodId { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class MyOrdersResponse
{
    public List<OrderPaymentResponse> Orders { get; set; } = new();
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
}

public class SavePaymentMethodResponse
{
    [JsonPropertyName("paymentMethodId")]
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodsResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class ReconciliationTransactionDto
{
    public string? TransactionId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? InitiationDate { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public int? MatchedOrderId { get; set; }
    public string? MatchMethod { get; set; }
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
}

public class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public bool Complete { get; set; } = true;
    public int PagesFetched { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<ReconciliationTransactionDto> PayPalTransactions { get; set; } = new();
    public List<ReconciliationTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedOrders { get; set; } = new();
    public int MatchedCount { get; set; }
}
