using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointResults
{
    public static IResult Error<T>(PaymentOperationResult<T> result)
    {
        return Results.Json(new
        {
            error = result.Error ?? "The request could not be completed.",
            code = result.ErrorCode
        }, statusCode: result.StatusCode);
    }
}

public class CardFieldsDto : BaseRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequestDto? BillingAddress { get; set; }

    public CardInput ToCardInput()
    {
        return new CardInput
        {
            Number = FirstNonEmpty(Number, CardNumber, CardNumberSnake) ?? string.Empty,
            Expiry = ResolveExpiry(),
            SecurityCode = FirstNonEmpty(SecurityCode, SecurityCodeSnake, Cvv, Cvc) ?? string.Empty,
            CardholderName = FirstNonEmpty(CardholderName, Name),
            BillingAddress = BillingAddress?.ToInput()
        };
    }

    private string ResolveExpiry()
    {
        var configured = FirstNonEmpty(Expiry, ExpiryDate, Expiration);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured!;
        }
        if (ExpiryMonth.HasValue && ExpiryYear.HasValue)
        {
            var year = ExpiryYear.Value < 100 ? 2000 + ExpiryYear.Value : ExpiryYear.Value;
            return $"{year:0000}-{ExpiryMonth.Value:00}";
        }
        return string.Empty;
    }

    public bool HasCardFields()
    {
        return !string.IsNullOrWhiteSpace(FirstNonEmpty(Number, CardNumber, CardNumberSnake))
            || !string.IsNullOrWhiteSpace(FirstNonEmpty(Expiry, ExpiryDate, Expiration));
    }

    protected static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class BillingAddressRequestDto
{
    public string? AddressLine1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    public string? Street { get; set; }
    public string? Line1 { get; set; }
    public string? AddressLine2 { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }
    public string? City { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
    public string? Country { get; set; }

    public BillingAddressInput ToInput()
    {
        return new BillingAddressInput
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, AddressLine1Snake, Street, Line1),
            AddressLine2 = FirstNonEmpty(AddressLine2, AddressLine2Snake),
            City = FirstNonEmpty(City, AdminArea2),
            State = FirstNonEmpty(State, AdminArea1),
            PostalCode = FirstNonEmpty(PostalCode, PostalCodeSnake, ZipCode),
            CountryCode = FirstNonEmpty(CountryCode, CountryCodeSnake, Country)
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class CardRequestDto : CardFieldsDto
{
}

public class OrderItemRequestDto
{
    public int CatalogItemId { get; set; }
    public int Id { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
    public int Units { get; set; }
}

public class ShippingAddressRequestDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? PostalCode { get; set; }
}

public class PlaceOrderRequest : BaseRequest
{
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
    public List<OrderItemRequestDto>? Items { get; set; }
    public ShippingAddressRequestDto? ShippingAddress { get; set; }
}

public class PlaceOrderResponse : BaseResponse
{
    public PlaceOrderResponse() { }
    public PlaceOrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderSummary? Order { get; set; }
}

public class PayOrderRequest : CardFieldsDto
{
    [JsonIgnore]
    public int OrderId { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public CardRequestDto? Card { get; set; }

    public CardInput? ResolveCard()
    {
        if (Card is not null)
        {
            return Card.ToCardInput();
        }
        return HasCardFields() ? ToCardInput() : null;
    }
}

public class PayOrderResponse : BaseResponse
{
    public PayOrderResponse() { }
    public PayOrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool Captured { get; set; }
    public OrderSummary? Order { get; set; }
    public PaymentSummary? Payment { get; set; }
}

public class FulfilOrderResponse : BaseResponse
{
    public FulfilOrderResponse() { }
    public FulfilOrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalCaptureId")]
    public string? PayPalCaptureId { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal PayPalFee { get; set; }
    public decimal Fee { get; set; }
    public decimal NetAmount { get; set; }
    public decimal NetProceeds { get; set; }
    public string Currency { get; set; } = string.Empty;
    public OrderSummary? Order { get; set; }
    public PaymentSummary? Payment { get; set; }
}

public class CancelOrderResponse : BaseResponse
{
    public CancelOrderResponse() { }
    public CancelOrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public OrderSummary? Order { get; set; }
    public PaymentSummary? Payment { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
    [JsonIgnore]
    public string CallerId { get; set; } = string.Empty;
    [JsonIgnore]
    public bool IsAdministrator { get; set; }
    public decimal? Amount { get; set; }
    public decimal? RefundAmount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonPropertyName("idempotency_key")]
    public string? IdempotencyKeySnake { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse() { }
    public RefundOrderResponse(Guid correlationId) : base(correlationId) { }

    public int RefundId { get; set; }
    public int OrderId { get; set; }
    [JsonPropertyName("paypalRefundId")]
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public RefundSummary? Refund { get; set; }
}

public class MyOrdersRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse() { }
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }

    public List<OrderSummary> Orders { get; set; } = new();
    public int Count => Orders.Count;
}

public class ReconciliationRequest : BaseRequest
{
    [JsonIgnore]
    public DateTimeOffset From { get; set; }
    [JsonIgnore]
    public DateTimeOffset To { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse() { }
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }

    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public List<PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    [JsonPropertyName("unmatchedPaypalTransactions")]
    public List<PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = new();
    public List<EshopPaymentRecord> EshopOrders { get; set; } = new();
    public List<EshopPaymentRecord> UnmatchedEshopOrders { get; set; } = new();
    public int PayPalTransactionCount => PayPalTransactions.Count;
    public int EshopOrderCount => EshopOrders.Count;
}

public class CreatePaymentMethodRequest : CardFieldsDto
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
    public CardRequestDto? Card { get; set; }

    public CardInput ResolveCard()
    {
        if (Card is not null)
        {
            return Card.ToCardInput();
        }
        return ToCardInput();
    }
}

public class PaymentMethodResponse : BaseResponse
{
    public PaymentMethodResponse() { }
    public PaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public int PaymentMethodId { get; set; }
    public int Id { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public PaymentMethodSummary? PaymentMethod { get; set; }
}

public class PaymentMethodsRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class PaymentMethodsResponse : BaseResponse
{
    public PaymentMethodsResponse() { }
    public PaymentMethodsResponse(Guid correlationId) : base(correlationId) { }

    public List<PaymentMethodSummary> PaymentMethods { get; set; } = new();
    public int Count => PaymentMethods.Count;
}

public class DeletePaymentMethodRequest : BaseRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse() { }
    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}

public class FulfilOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}




