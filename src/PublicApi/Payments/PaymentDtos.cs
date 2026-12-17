using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentApiException : Exception
{
    public PaymentApiException(int statusCode, string message, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? DebugId { get; }

    public static PaymentApiException BadRequest(string message) => new((int)HttpStatusCode.BadRequest, message);
    public static PaymentApiException NotFound(string message) => new((int)HttpStatusCode.NotFound, message);
    public static PaymentApiException Conflict(string message, string? debugId = null) => new((int)HttpStatusCode.Conflict, message, debugId);
    public static PaymentApiException Unprocessable(string message, string? debugId = null) => new((int)HttpStatusCode.UnprocessableEntity, message, debugId);
}

public sealed class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }

    public int ResolvedCatalogItemId => CatalogItemId != 0 ? CatalogItemId : (ProductId ?? 0);
    public int ResolvedQuantity => Quantity != 0 ? Quantity : (Units ?? 0);
}

public sealed class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class CreateOrderRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }
}

public sealed class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class CardDetailsRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public string? ResolvedNumber => !string.IsNullOrWhiteSpace(Number) ? Number : CardNumber;
    public string? ResolvedExpiry => !string.IsNullOrWhiteSpace(Expiry) ? Expiry : ExpiryDate;
    public string? ResolvedSecurityCode => !string.IsNullOrWhiteSpace(SecurityCode) ? SecurityCode : (!string.IsNullOrWhiteSpace(Cvv) ? Cvv : Cvc);
    public string? ResolvedName => !string.IsNullOrWhiteSpace(Name) ? Name : CardholderName;
}

public sealed class PayOrderRequest
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsRequest? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public sealed class RefundOrderRequest
{
    public decimal? Amount { get; set; }
    public string? Reason { get; set; }
    public string? IdempotencyKey { get; set; }
}

public sealed class SavePaymentMethodRequest
{
    public CardDetailsRequest? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public sealed class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public sealed class PaymentStateResponse
{
    public string Status { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? FailureReason { get; set; }
}

public sealed class RefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RefundOrderResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
}

public sealed class OrderResponse
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
    public PaymentStateResponse Payment { get; set; } = new();
    public List<RefundResponse> Refunds { get; set; } = new();
}

public sealed class MyOrdersResponse
{
    public List<OrderResponse> Orders { get; set; } = new();
}

public sealed class SavedPaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SavedPaymentMethodListResponse
{
    public List<SavedPaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public sealed class PayPalTransactionResponse
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public sealed class ReconciliationOrderResponse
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
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<RefundResponse> Refunds { get; set; } = new();
}

public sealed class ReconciliationMatchResponse
{
    public int OrderId { get; set; }
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? EventCode { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? MatchBasis { get; set; }
}

public sealed class ReconciliationSummaryResponse
{
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedCount { get; set; }
    public int PayPalOnlyCount { get; set; }
    public int EshopOnlyCount { get; set; }
}

public sealed class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionResponse> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderResponse> EshopOrders { get; set; } = new();
    public List<ReconciliationMatchResponse> Matched { get; set; } = new();
    public List<PayPalTransactionResponse> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrderResponse> EshopOnly { get; set; } = new();
    public ReconciliationSummaryResponse Summary { get; set; } = new();
    public bool IsTruncated { get; set; }
    public int PagesFetched { get; set; }
    public int? TotalPages { get; set; }
}
