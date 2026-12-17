using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }

    public int ResolveCatalogItemId() => CatalogItemId != 0 ? CatalogItemId : (Id ?? 0);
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

public class CreateOrderRequest
{
    public List<OrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }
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
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class SavePaymentMethodRequest : CardRequest
{
    public CardRequest? Card { get; set; }
}

public class PayOrderRequest : CardRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
    public int? PaymentMethodId { get; set; }
    public CardRequest? Card { get; set; }
}

public class FulfilOrderRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class RefundRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
    public string? Reason { get; set; }
}

public class DeletePaymentMethodRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }
}

public class ReconciliationRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class MyOrdersResponse
{
    public List<OrderView> Orders { get; set; } = new();
}

public class PaymentMethodListResponse
{
    public List<SavedPaymentMethodView> PaymentMethods { get; set; } = new();
}

public static class PaymentEndpointMapper
{
    public static PayPalCardInput ToPayPalCard(CardRequest? card, BillingAddressRequest? fallbackBillingAddress = null)
    {
        if (card == null)
        {
            return new PayPalCardInput();
        }

        var address = card.BillingAddress ?? fallbackBillingAddress;
        return new PayPalCardInput
        {
            Name = card.Name ?? card.CardholderName ?? string.Empty,
            Number = card.Number ?? card.CardNumber ?? string.Empty,
            Expiry = card.Expiry ?? card.Expiration ?? string.Empty,
            SecurityCode = card.SecurityCode ?? card.Cvv ?? card.Cvc ?? string.Empty,
            BillingAddress = address == null
                ? null
                : new PayPalAddressInput
                {
                    AddressLine1 = address.AddressLine1 ?? address.Street,
                    AddressLine2 = address.AddressLine2,
                    AdminArea1 = address.AdminArea1 ?? address.State,
                    AdminArea2 = address.AdminArea2 ?? address.City,
                    PostalCode = address.PostalCode ?? address.ZipCode,
                    CountryCode = address.CountryCode ?? address.Country ?? string.Empty
                }
        };
    }

    public static bool HasCardDetails(CardRequest? card)
    {
        if (card == null)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(card.Number ?? card.CardNumber)
            || !string.IsNullOrWhiteSpace(card.Expiry ?? card.Expiration)
            || !string.IsNullOrWhiteSpace(card.SecurityCode ?? card.Cvv ?? card.Cvc);
    }
}
