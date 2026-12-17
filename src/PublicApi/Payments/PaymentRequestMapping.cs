using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentRequestMapping
{
    public static string GetUserName(ClaimsPrincipal user)
    {
        return user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? string.Empty;
    }

    public static CardDetails? ToCardDetails(CardDetailsRequest? request)
    {
        if (request is null)
        {
            return null;
        }

        var nested = (request as CreatePaymentMethodRequest)?.Card ?? (request as PayOrderRequest)?.Card;
        var source = nested ?? request;
        if (!HasCardFields(source))
        {
            return null;
        }

        var number = FirstNonEmpty(source.Number, source.CardNumber) ?? string.Empty;
        var expiry = FirstNonEmpty(source.Expiry, source.ExpiryDate, source.Expiration);
        var expiryMonth = source.ExpiryMonth ?? source.ExpMonth;
        var expiryYear = source.ExpiryYear ?? source.ExpYear;
        if (string.IsNullOrWhiteSpace(expiry) && expiryMonth.HasValue && expiryYear.HasValue)
        {
            expiry = $"{expiryYear.Value:D4}-{expiryMonth.Value:D2}";
        }
        var securityCode = FirstNonEmpty(source.SecurityCode, source.Cvv, source.Cvc) ?? string.Empty;
        var name = FirstNonEmpty(source.Name, source.CardholderName) ?? string.Empty;
        var billingAddress = MapBillingAddress(source.BillingAddress);

        return new CardDetails(number, expiry ?? string.Empty, securityCode, name, billingAddress);
    }

    private static bool HasCardFields(CardDetailsRequest request)
    {
        return !string.IsNullOrWhiteSpace(request.Number)
            || !string.IsNullOrWhiteSpace(request.CardNumber)
            || !string.IsNullOrWhiteSpace(request.Expiry)
            || !string.IsNullOrWhiteSpace(request.ExpiryDate)
            || !string.IsNullOrWhiteSpace(request.Expiration)
            || request.ExpiryMonth.HasValue
            || request.ExpiryYear.HasValue
            || request.ExpMonth.HasValue
            || request.ExpYear.HasValue
            || !string.IsNullOrWhiteSpace(request.SecurityCode)
            || !string.IsNullOrWhiteSpace(request.Cvv)
            || !string.IsNullOrWhiteSpace(request.Cvc)
            || !string.IsNullOrWhiteSpace(request.Name)
            || !string.IsNullOrWhiteSpace(request.CardholderName)
            || request.BillingAddress is not null;
    }

    private static BillingAddressDetails? MapBillingAddress(BillingAddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }

        return new BillingAddressDetails(
            FirstNonEmpty(address.AddressLine1, address.Street),
            address.AddressLine2,
            FirstNonEmpty(address.City, address.AdminArea2),
            FirstNonEmpty(address.State, address.AdminArea1),
            FirstNonEmpty(address.PostalCode, address.ZipCode, address.Zip),
            FirstNonEmpty(address.CountryCode, address.Country));
    }

    public static Address? ToAddress(ShippingAddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }

        var street = FirstNonEmpty(address.Street, address.AddressLine1);
        var city = address.City;
        var state = address.State;
        var country = FirstNonEmpty(address.Country, address.CountryCode);
        var zipCode = FirstNonEmpty(address.ZipCode, address.PostalCode);
        if (street is null && city is null && state is null && country is null && zipCode is null)
        {
            return null;
        }

        return new Address(
            string.IsNullOrWhiteSpace(street) ? "Unknown" : street,
            string.IsNullOrWhiteSpace(city) ? "Unknown" : city,
            state ?? string.Empty,
            string.IsNullOrWhiteSpace(country) ? "US" : country,
            string.IsNullOrWhiteSpace(zipCode) ? "00000" : zipCode);
    }

    public static PaymentMethodDto ToDto(PaymentMethod paymentMethod)
    {
        return new PaymentMethodDto
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand,
            Last4 = paymentMethod.Last4,
            CardholderName = paymentMethod.CardholderName,
            ExpiryMonth = paymentMethod.ExpiryMonth,
            ExpiryYear = paymentMethod.ExpiryYear,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? CardholderName { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class CreatePaymentMethodResponse : BaseResponse
{
    public CreatePaymentMethodResponse()
    {
    }

    public CreatePaymentMethodResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? CardholderName { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse()
    {
    }

    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class RefundResponse : BaseResponse
{
    public RefundResponse()
    {
    }

    public RefundResponse(Guid correlationId) : base(correlationId)
    {
    }

    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string? CaptureId { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Note { get; set; }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse()
    {
    }

    public MyOrdersResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<OrderResponse> Orders { get; set; } = new();
}
