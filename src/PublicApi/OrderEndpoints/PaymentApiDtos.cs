using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Street { get; set; }
    public string? ZipCode { get; set; }
    public string? Country { get; set; }
}

public class CardRequestDto
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public PayPalCardDetails ToPayPalCardDetails()
    {
        var address = BillingAddress is null ? null : new PayPalBillingAddress
        {
            AddressLine1 = BillingAddress.AddressLine1 ?? BillingAddress.Street,
            AddressLine2 = BillingAddress.AddressLine2,
            City = BillingAddress.City,
            State = BillingAddress.State,
            PostalCode = BillingAddress.PostalCode ?? BillingAddress.ZipCode,
            CountryCode = BillingAddress.CountryCode ?? BillingAddress.Country ?? "US"
        };

        return new PayPalCardDetails
        {
            Name = Name ?? CardholderName ?? string.Empty,
            Number = Number ?? string.Empty,
            Expiry = Expiry ?? string.Empty,
            SecurityCode = SecurityCode ?? Cvv ?? string.Empty,
            BillingAddress = address
        };
    }
}

public class CardInput : BaseRequest
{
    public CardRequestDto? Card { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public CardRequestDto? ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }

        var number = CardNumber ?? Number;
        if (!string.IsNullOrWhiteSpace(number))
        {
            return new CardRequestDto
            {
                Name = CardholderName ?? Name,
                Number = number,
                Expiry = Expiry,
                SecurityCode = SecurityCode ?? Cvv,
                BillingAddress = BillingAddress
            };
        }

        return null;
    }
}

public class PayOrderRequest : CardInput
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }
}

public class CreatePaymentMethodRequest : CardInput
{
}
