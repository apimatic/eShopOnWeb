using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }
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
}

public class CardRequest : BaseRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class BillingAddressRequest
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

public class PayOrderRequest : CardRequest
{
    public int OrderId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }
    public CardRequest? Card { get; set; }
    public CardRequest? CardDetails { get; set; }
}

public class CreatePaymentMethodRequest : CardRequest
{
    public CardRequest? Card { get; set; }
    public CardRequest? CardDetails { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Note { get; set; }
    public string? Reason { get; set; }
}

public static class PaymentRequestMapping
{
    public static Address ToAddress(ShippingAddressRequest? request)
    {
        if (request == null)
        {
            return new Address("123 Main St", "San Francisco", "CA", "US", "94105");
        }

        var street = FirstNonEmpty(request.Street, request.AddressLine1, "123 Main St");
        var city = FirstNonEmpty(request.City, request.AdminArea2, "San Francisco");
        var state = FirstNonEmpty(request.State, request.AdminArea1, "CA");
        var country = FirstNonEmpty(request.Country, request.CountryCode, "US");
        var zip = FirstNonEmpty(request.ZipCode, request.PostalCode, "94105");
        return new Address(street, city, state, country, zip);
    }

    public static CardDetailsCommand ToCardCommand(CardRequest? request)
    {
        request ??= new CardRequest();
        var billing = request.BillingAddress;
        return new CardDetailsCommand
        {
            Number = request.Number ?? request.CardNumber,
            Expiry = request.Expiry ?? request.Expiration,
            ExpiryMonth = request.ExpiryMonth,
            ExpiryYear = request.ExpiryYear,
            SecurityCode = request.SecurityCode ?? request.Cvv ?? request.Cvc,
            Name = request.Name ?? request.CardholderName,
            AddressLine1 = billing?.AddressLine1 ?? billing?.Street,
            AddressLine2 = billing?.AddressLine2,
            AdminArea1 = billing?.AdminArea1 ?? billing?.State,
            AdminArea2 = billing?.AdminArea2 ?? billing?.City,
            PostalCode = billing?.PostalCode ?? billing?.ZipCode,
            CountryCode = billing?.CountryCode ?? billing?.Country
        };
    }

    public static CardRequest ResolveCard(CardRequest request)
    {
        if (request is PayOrderRequest pay)
        {
            return pay.Card ?? pay.CardDetails ?? pay;
        }

        if (request is CreatePaymentMethodRequest create)
        {
            return create.Card ?? create.CardDetails ?? create;
        }

        return request;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }
}
