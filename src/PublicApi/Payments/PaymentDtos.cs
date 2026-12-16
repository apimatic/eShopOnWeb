using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }

    public IReadOnlyList<OrderItemRequest> ResolveItems()
    {
        return Items ?? OrderItems ?? new List<OrderItemRequest>();
    }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }
    public int? Qty { get; set; }

    public int ResolveCatalogItemId()
    {
        if (CatalogItemId > 0) return CatalogItemId;
        if (ItemId.HasValue && ItemId.Value > 0) return ItemId.Value;
        if (ProductId.HasValue && ProductId.Value > 0) return ProductId.Value;
        return Id ?? 0;
    }

    public int ResolveQuantity()
    {
        return Quantity > 0 ? Quantity : (Qty ?? 0);
    }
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
}

public class CardBillingAddressInput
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
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public CardBillingAddressInput? BillingAddress { get; set; }

    public string? ResolveName() => FirstNonEmpty(Name, CardholderName);
    public string? ResolveNumber() => FirstNonEmpty(Number, CardNumber)?.Replace(" ", string.Empty).Replace("-", string.Empty);

    public string? ResolveExpiry()
    {
        var expiry = FirstNonEmpty(Expiry, Expiration);
        if (!string.IsNullOrWhiteSpace(expiry))
        {
            return expiry;
        }

        if (ExpiryMonth.HasValue && ExpiryYear.HasValue)
        {
            return $"{ExpiryYear.Value}-{ExpiryMonth.Value:00}";
        }

        return null;
    }
    public string? ResolveSecurityCode() => FirstNonEmpty(SecurityCode, Cvv, Cvc);

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}

public class PayOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? PaymentMethodId { get; set; }
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? SavedCardId { get; set; }
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? SavedPaymentMethodId { get; set; }
    public CardInput? Card { get; set; }
    public CardInput? CardDetails { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public CardBillingAddressInput? BillingAddress { get; set; }

    public int? ResolvePaymentMethodId() => PaymentMethodId ?? SavedCardId ?? SavedPaymentMethodId;

    public CardInput? ResolveCard()
    {
        if (Card is not null) return Card;
        if (CardDetails is not null) return CardDetails;

        if (string.IsNullOrWhiteSpace(Number)
            && string.IsNullOrWhiteSpace(CardNumber)
            && string.IsNullOrWhiteSpace(Name)
            && string.IsNullOrWhiteSpace(CardholderName)
            && string.IsNullOrWhiteSpace(Expiry)
            && string.IsNullOrWhiteSpace(Expiration)
            && !ExpiryMonth.HasValue
            && !ExpiryYear.HasValue)
        {
            return null;
        }

        return new CardInput
        {
            Number = Number ?? CardNumber,
            Name = Name ?? CardholderName,
            Expiry = Expiry ?? Expiration,
            ExpiryMonth = ExpiryMonth,
            ExpiryYear = ExpiryYear,
            SecurityCode = SecurityCode,
            Cvv = Cvv,
            Cvc = Cvc,
            BillingAddress = BillingAddress
        };
    }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardInput? Card { get; set; }
    public CardInput? CardDetails { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public CardBillingAddressInput? BillingAddress { get; set; }
    public string? Alias { get; set; }

    public CardInput? ResolveCard()
    {
        if (Card is not null) return Card;
        if (CardDetails is not null) return CardDetails;

        if (string.IsNullOrWhiteSpace(Number)
            && string.IsNullOrWhiteSpace(CardNumber)
            && string.IsNullOrWhiteSpace(Name)
            && string.IsNullOrWhiteSpace(CardholderName)
            && string.IsNullOrWhiteSpace(Expiry)
            && string.IsNullOrWhiteSpace(Expiration)
            && !ExpiryMonth.HasValue
            && !ExpiryYear.HasValue)
        {
            return null;
        }

        return new CardInput
        {
            Number = Number ?? CardNumber,
            Name = Name ?? CardholderName,
            Expiry = Expiry ?? Expiration,
            ExpiryMonth = ExpiryMonth,
            ExpiryYear = ExpiryYear,
            SecurityCode = SecurityCode,
            Cvv = Cvv,
            Cvc = Cvc,
            BillingAddress = BillingAddress
        };
    }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? RequestId { get; set; }
    public string? Reason { get; set; }
    public string? Note { get; set; }

    public string ResolveIdempotencyKey()
    {
        return (IdempotencyKey ?? Key ?? RequestId ?? string.Empty).Trim();
    }
}

public class OrderIdRequest : BaseRequest
{
    public int OrderId { get; set; }

    public OrderIdRequest() { }

    public OrderIdRequest(int orderId)
    {
        OrderId = orderId;
    }
}

public class PaymentMethodIdRequest : BaseRequest
{
    public int PaymentMethodId { get; set; }

    public PaymentMethodIdRequest() { }

    public PaymentMethodIdRequest(int paymentMethodId)
    {
        PaymentMethodId = paymentMethodId;
    }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class ShippingAddressResponse
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class CreateOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public List<OrderItemResponse> Items { get; set; } = new();
}

public class PayOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public decimal AuthorizedAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PayPalOrderId { get; set; } = string.Empty;
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int? PaymentMethodId { get; set; }
}

public class FulfilOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string CaptureStatus { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal FeeAmount { get; set; }
    public decimal NetAmount { get; set; }
    public decimal NetProceeds { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
}

public class CancelOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class RefundOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public string RefundStatus { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string CaptureId { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentRefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderPaymentResponse
{
    public string Status { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? FeeAmount { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? NetProceeds { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundableAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public int? PaymentMethodId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<PaymentRefundResponse> Refunds { get; set; } = new();
}

public class OrderSummaryResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public ShippingAddressResponse ShipToAddress { get; set; } = new();
    public List<OrderItemResponse> Items { get; set; } = new();
    public OrderPaymentResponse? Payment { get; set; }
}

public class MyOrdersResponse : BaseResponse
{
    public List<OrderSummaryResponse> Orders { get; set; } = new();
}

public class SavePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public string MaskedNumber { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public string MaskedNumber { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public class ReconciliationPayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? Fee { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? Note { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
    public string? Discrepancy { get; set; }
}

public class ReconciliationEshopOrder
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
    public bool Matched { get; set; }
    public string? Discrepancy { get; set; }
}

public class ReconciliationSummary
{
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int MatchedOrderCount { get; set; }
    public int UnmatchedPayPalTransactionCount { get; set; }
    public int UnmatchedEshopOrderCount { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    [JsonPropertyName("from")]
    public DateTimeOffset From { get; set; }

    [JsonPropertyName("to")]
    public DateTimeOffset To { get; set; }

    [JsonPropertyName("paypalTransactions")]
    public List<ReconciliationPayPalTransaction> PayPalTransactions { get; set; } = new();

    [JsonPropertyName("eshopOrders")]
    public List<ReconciliationEshopOrder> EshopOrders { get; set; } = new();

    [JsonPropertyName("unmatchedPayPalTransactions")]
    public List<ReconciliationPayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new();

    [JsonPropertyName("unmatchedEshopOrders")]
    public List<ReconciliationEshopOrder> UnmatchedEshopOrders { get; set; } = new();

    [JsonPropertyName("summary")]
    public ReconciliationSummary Summary { get; set; } = new();
}
