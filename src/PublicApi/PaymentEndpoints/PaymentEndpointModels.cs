using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CardAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    public CardAddressInput ToInput()
    {
        return new CardAddressInput
        {
            AddressLine1 = AddressLine1,
            AddressLine2 = AddressLine2,
            City = City,
            State = State,
            PostalCode = PostalCode,
            CountryCode = CountryCode
        };
    }
}

public class CardRequest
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
    public CardAddressRequest? BillingAddress { get; set; }

    public bool HasAnyData()
    {
        return !string.IsNullOrWhiteSpace(Name) ||
               !string.IsNullOrWhiteSpace(CardholderName) ||
               !string.IsNullOrWhiteSpace(Number) ||
               !string.IsNullOrWhiteSpace(CardNumber) ||
               !string.IsNullOrWhiteSpace(Expiry) ||
               !string.IsNullOrWhiteSpace(Expiration) ||
               !string.IsNullOrWhiteSpace(SecurityCode) ||
               !string.IsNullOrWhiteSpace(Cvv) ||
               !string.IsNullOrWhiteSpace(Cvc) ||
               BillingAddress is not null;
    }

    public CardDetailsInput ToInput()
    {
        return new CardDetailsInput
        {
            Name = FirstNonEmpty(Name, CardholderName),
            Number = FirstNonEmpty(Number, CardNumber),
            Expiry = FirstNonEmpty(Expiry, Expiration),
            SecurityCode = FirstNonEmpty(SecurityCode, Cvv, Cvc),
            BillingAddress = BillingAddress?.ToInput()
        };
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
    }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }

    public int ResolvedQuantity()
    {
        return Quantity > 0 ? Quantity : Units ?? 0;
    }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }

    [JsonIgnore]
    public string CallerId { get; set; } = string.Empty;
}

public class PayOrderRequest : BaseRequest
{
    public CardRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public CardAddressRequest? BillingAddress { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string CallerId { get; set; } = string.Empty;

    public CardDetailsInput? ResolveCard()
    {
        if (Card is not null && Card.HasAnyData())
        {
            return Card.ToInput();
        }

        var flat = new CardRequest
        {
            CardNumber = CardNumber,
            Expiry = Expiry,
            Expiration = Expiration,
            SecurityCode = SecurityCode,
            Cvv = Cvv,
            Cvc = Cvc,
            CardholderName = CardholderName,
            Name = Name,
            BillingAddress = BillingAddress
        };

        return flat.HasAnyData() ? flat.ToInput() : null;
    }
}

public class FulfilOrderRequest : BaseRequest
{
    public int OrderId { get; set; }

    public FulfilOrderRequest(int orderId)
    {
        OrderId = orderId;
    }
}

public class CancelOrderRequest : BaseRequest
{
    public int OrderId { get; set; }

    public CancelOrderRequest(int orderId)
    {
        OrderId = orderId;
    }
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
    public string? Reason { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string CallerId { get; set; } = string.Empty;

    [JsonIgnore]
    public string? HeaderIdempotencyKey { get; set; }
}

public class CreatePaymentMethodRequest : BaseRequest
{
    public CardRequest? Card { get; set; }
    public string? Alias { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public CardAddressRequest? BillingAddress { get; set; }

    [JsonIgnore]
    public string CallerId { get; set; } = string.Empty;

    public CardDetailsInput ResolveCard()
    {
        if (Card is not null && Card.HasAnyData())
        {
            return Card.ToInput();
        }

        return new CardRequest
        {
            CardNumber = CardNumber,
            Expiry = Expiry,
            Expiration = Expiration,
            SecurityCode = SecurityCode,
            Cvv = Cvv,
            Cvc = Cvc,
            CardholderName = CardholderName,
            Name = Name,
            BillingAddress = BillingAddress
        }.ToInput();
    }
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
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

public class RefundResponse
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? NoteToPayer { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderPaymentResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public List<OrderItemResponse> Items { get; set; } = new();

    public string? InvoiceId { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public List<RefundResponse> Refunds { get; set; } = new();
}

public class RefundOrderResponse : BaseResponse
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public RefundResponse Refund { get; set; } = new();
    public OrderPaymentResponse Order { get; set; } = new();
}

public class PaymentMethodDto
{
    [JsonPropertyName("paymentMethodId")]
    public int PaymentMethodId { get; set; }
    public string? Alias { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

public class CreatePaymentMethodResponse : BaseResponse
{
    [JsonPropertyName("paymentMethodId")]
    public int PaymentMethodId { get; set; }
    public string? Alias { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class MyOrdersResponse : BaseResponse
{
    public List<OrderPaymentResponse> Orders { get; set; } = new();
}

public class ReconciliationResponse : BaseResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public IReadOnlyList<ReconciliationTransaction> PayPalTransactions { get; set; } = Array.Empty<ReconciliationTransaction>();
    public IReadOnlyList<ReconciliationOrder> EshopOrders { get; set; } = Array.Empty<ReconciliationOrder>();
    public IReadOnlyList<ReconciliationMatch> Matched { get; set; } = Array.Empty<ReconciliationMatch>();
    public IReadOnlyList<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = Array.Empty<ReconciliationTransaction>();
    public IReadOnlyList<ReconciliationOrder> UnmatchedOrders { get; set; } = Array.Empty<ReconciliationOrder>();
}

public static class OrderResponseMapper
{
    public static CreateOrderResponse ToCreatedResponse(Order order)
    {
        return new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            Items = MapItems(order)
        };
    }

    public static OrderPaymentResponse ToPaymentResponse(Order order)
    {
        var captured = order.CapturedAmount ?? 0m;
        var refundable = Math.Max(0m, captured - order.RefundedAmount);
        return new OrderPaymentResponse
        {
            OrderId = order.Id,
            OrderStatus = order.Status.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency,
            OrderDate = order.OrderDate,
            Items = MapItems(order),
            InvoiceId = order.InvoiceId,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.PayPalAuthorizationStatus,
            AuthorizedAt = order.PaymentAuthorizedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.PayPalCaptureStatus,
            CapturedAt = order.PaymentCapturedAt,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = refundable,
            SavedPaymentMethodId = order.SavedPaymentMethodId,
            CardLast4 = order.PaymentCardLast4,
            CardBrand = order.PaymentCardBrand,
            Refunds = order.Refunds.Select(r => new RefundResponse
            {
                RefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                NoteToPayer = r.NoteToPayer,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }

    private static List<OrderItemResponse> MapItems(Order order)
    {
        return order.OrderItems.Select(i => new OrderItemResponse
        {
            CatalogItemId = i.ItemOrdered.CatalogItemId,
            ProductName = i.ItemOrdered.ProductName,
            UnitPrice = i.UnitPrice,
            Quantity = i.Units,
            LineTotal = i.UnitPrice * i.Units
        }).ToList();
    }
}
