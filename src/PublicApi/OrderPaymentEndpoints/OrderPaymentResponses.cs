using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class CreateOrderResponse : OrderDetailDto
{
    public CreateOrderResponse() { }
    public CreateOrderResponse(OrderDetailDto source)
    {
        OrderId = source.OrderId;
        BuyerId = source.BuyerId;
        OrderDate = source.OrderDate;
        Total = source.Total;
        Currency = source.Currency;
        PaymentStatus = source.PaymentStatus;
        FulfilmentStatus = source.FulfilmentStatus;
        PayPalOrderId = source.PayPalOrderId;
        AuthorizationId = source.AuthorizationId;
        AuthorizationStatus = source.AuthorizationStatus;
        CaptureId = source.CaptureId;
        CaptureStatus = source.CaptureStatus;
        CapturedAmount = source.CapturedAmount;
        PayPalFee = source.PayPalFee;
        NetAmount = source.NetAmount;
        RefundedAmount = source.RefundedAmount;
        ShipToAddress = source.ShipToAddress;
        Items = source.Items;
        Payment = source.Payment;
    }
}

public class PayOrderResponse
{
    public int OrderId { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public PaymentDto? Payment { get; set; }
}

public class FulfilOrderResponse
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public PaymentDto? Payment { get; set; }
}

public class CancelOrderResponse
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public PaymentDto? Payment { get; set; }
}

public class RefundOrderResponse
{
    public int RefundId { get; set; }
    public string PayPalRefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class MyOrdersResponse
{
    public List<OrderDetailDto> Orders { get; set; } = new();
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class CreatePaymentMethodResponse : PaymentMethodDto
{
    public CreatePaymentMethodResponse() { }
    public CreatePaymentMethodResponse(PaymentMethodDto source)
    {
        PaymentMethodId = source.PaymentMethodId;
        Brand = source.Brand;
        Last4 = source.Last4;
        Expiry = source.Expiry;
        Alias = source.Alias;
        CreatedAt = source.CreatedAt;
    }
}

public class ListPaymentMethodsResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
}

public static class OrderPaymentRequestMapper
{
    public static ShippingAddressInput? ToShippingAddress(ShippingAddressRequest? source)
    {
        if (source == null)
        {
            return null;
        }

        return new ShippingAddressInput
        {
            Street = source.Street ?? source.AddressLine1,
            City = source.City,
            State = source.State,
            Country = source.Country ?? source.CountryCode,
            ZipCode = source.ZipCode ?? source.PostalCode
        };
    }

    public static PaymentCardInput? ToCard(CardPaymentRequest? card)
    {
        if (card == null)
        {
            return null;
        }

        return new PaymentCardInput
        {
            Number = card.Number ?? card.CardNumber ?? string.Empty,
            Expiry = card.Expiry ?? card.ExpiryDate ?? string.Empty,
            SecurityCode = card.SecurityCode ?? card.Cvv ?? card.Cvc ?? string.Empty,
            Name = card.Name ?? card.CardholderName ?? string.Empty,
            BillingAddress = ToShippingAddress(card.BillingAddress)
        };
    }

    public static PaymentCardInput? ToCard(PayOrderRequest request)
    {
        if (request.Card != null)
        {
            return ToCard(request.Card);
        }

        var hasFlat = !string.IsNullOrWhiteSpace(request.CardNumber) ||
                      !string.IsNullOrWhiteSpace(request.Number) ||
                      !string.IsNullOrWhiteSpace(request.Expiry) ||
                      !string.IsNullOrWhiteSpace(request.ExpiryDate) ||
                      !string.IsNullOrWhiteSpace(request.SecurityCode) ||
                      !string.IsNullOrWhiteSpace(request.Cvv) ||
                      !string.IsNullOrWhiteSpace(request.Cvc);
        if (!hasFlat)
        {
            return null;
        }

        return new PaymentCardInput
        {
            Number = request.CardNumber ?? request.Number ?? string.Empty,
            Expiry = request.Expiry ?? request.ExpiryDate ?? string.Empty,
            SecurityCode = request.SecurityCode ?? request.Cvv ?? request.Cvc ?? string.Empty,
            Name = request.Name ?? request.CardholderName ?? string.Empty,
            BillingAddress = ToShippingAddress(request.BillingAddress)
        };
    }

    public static PaymentCardInput? ToCard(CreatePaymentMethodRequest request)
    {
        if (request.Card != null)
        {
            return ToCard(request.Card);
        }

        return new PaymentCardInput
        {
            Number = request.CardNumber ?? request.Number ?? string.Empty,
            Expiry = request.Expiry ?? request.ExpiryDate ?? string.Empty,
            SecurityCode = request.SecurityCode ?? request.Cvv ?? request.Cvc ?? string.Empty,
            Name = request.Name ?? request.CardholderName ?? string.Empty,
            BillingAddress = ToShippingAddress(request.BillingAddress)
        };
    }

    public static int? ToIntOrNull(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
