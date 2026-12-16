using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsAdmin { get; set; }
}

public class CardInputRequest : PaymentRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class BillingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class SavePaymentMethodRequest : CardInputRequest
{
    public CardInputRequest? Card { get; set; }
    public string? Alias { get; set; }
}

public class PayOrderRequest : CardInputRequest
{
    public CardInputRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderRequest : PaymentRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }
}

public class RefundOrderRequest : PaymentRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class PaymentRefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PaymentDetailsDto
{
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
    public decimal RefundableAmount { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<PaymentRefundDto> Refunds { get; set; } = new();
}

public class OrderResponseDto
{
    public int OrderId { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? ShippingStreet { get; set; }
    public string? ShippingCity { get; set; }
    public string? ShippingState { get; set; }
    public string? ShippingCountry { get; set; }
    public string? ShippingZipCode { get; set; }
    public PaymentDetailsDto Payment { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
}

public class MyOrdersResponse
{
    public List<OrderResponseDto> Orders { get; set; } = new();
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodListResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}

public class RefundOrderResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
}

public class ReconciliationPayPalTransactionDto
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = string.Empty;
    public string? MatchReason { get; set; }
}

public class ReconciliationEshopOrderDto
{
    public int OrderId { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<string> MatchedPayPalTransactionIds { get; set; } = new();
    public string MatchStatus { get; set; } = string.Empty;
}

public class ReconciliationSummaryDto
{
    public int PaypalTransactionCount { get; set; }
    public int MatchedPaypalTransactionCount { get; set; }
    public int UnmatchedPaypalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedEshopOrderCount { get; set; }
    public int UnmatchedEshopOrderCount { get; set; }
}

public class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationPayPalTransactionDto> PaypalTransactions { get; set; } = new();
    public List<ReconciliationEshopOrderDto> EshopOrders { get; set; } = new();
    public List<ReconciliationPayPalTransactionDto> UnmatchedPaypalTransactions { get; set; } = new();
    public List<ReconciliationEshopOrderDto> UnmatchedEshopOrders { get; set; } = new();
    public ReconciliationSummaryDto Summary { get; set; } = new();
    public int PaypalTotalItems { get; set; }
    public int PaypalTotalPages { get; set; }
    public int ReturnedTransactions { get; set; }
    public int PagesFetched { get; set; }
    public bool Truncated { get; set; }
    public string? TruncationReason { get; set; }
    public string ReportingLagNote { get; set; } = string.Empty;
}
