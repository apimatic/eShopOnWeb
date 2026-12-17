using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class AddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderRequest
{
    public List<OrderItemRequest> Items { get; set; } = new();
    public AddressRequest? ShippingAddress { get; set; }
}

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardDetailsRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class PayOrderRequest
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsRequest? Card { get; set; }

    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public CardDetailsRequest? ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }
        if (!string.IsNullOrWhiteSpace(Name) || !string.IsNullOrWhiteSpace(Number)
            || !string.IsNullOrWhiteSpace(Expiry) || !string.IsNullOrWhiteSpace(SecurityCode))
        {
            return new CardDetailsRequest
            {
                Name = Name,
                Number = Number,
                Expiry = Expiry,
                SecurityCode = SecurityCode,
                BillingAddress = BillingAddress
            };
        }
        return null;
    }
}

public class SavePaymentMethodRequest
{
    public CardDetailsRequest? Card { get; set; }

    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public CardDetailsRequest? ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }
        if (!string.IsNullOrWhiteSpace(Name) || !string.IsNullOrWhiteSpace(Number)
            || !string.IsNullOrWhiteSpace(Expiry) || !string.IsNullOrWhiteSpace(SecurityCode))
        {
            return new CardDetailsRequest
            {
                Name = Name,
                Number = Number,
                Expiry = Expiry,
                SecurityCode = SecurityCode,
                BillingAddress = BillingAddress
            };
        }
        return null;
    }
}

public class RefundRequest
{
    public decimal? Amount { get; set; }
    public string? Reason { get; set; }
    public string? Note { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class CreateOrderResponse
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
}

public class RefundDetailsResponse
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentDetailsResponse
{
    public string Provider { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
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
    public decimal RemainingRefundable { get; set; }
    public List<RefundDetailsResponse> Refunds { get; set; } = new();
}

public class PaymentStateResponse
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemResponse> Items { get; set; } = new();
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public List<RefundDetailsResponse> Refunds { get; set; } = new();
    public PaymentDetailsResponse? Payment { get; set; }
}

public class RefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IdempotentReplay { get; set; }
}

public class SavedPaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string Provider { get; set; } = "PayPal";
    public string Brand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public string? CardType { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ReconciliationSummary
{
    public int PaypalTransactionCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int UnmatchedPaypalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedEshopOrderCount { get; set; }
    public int UnmatchedEshopOrderCount { get; set; }
}

public class ReconciliationTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? FeeCurrency { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
    public int? OrderId { get; set; }
    public bool Matched { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public bool Matched { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
}

public class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public ReconciliationSummary Summary { get; set; } = new();
    public List<ReconciliationTransaction> Transactions { get; set; } = new();
    public List<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> EshopOrders { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedEshopOrders { get; set; } = new();
}

public class ListOrdersResponse
{
    public List<PaymentStateResponse> Orders { get; set; } = new();
}

public class ListPaymentMethodsResponse
{
    public List<SavedPaymentMethodResponse> PaymentMethods { get; set; } = new();
}
