using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }

    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }

    public PayPalBillingAddress? ToPayPalBillingAddress()
    {
        var result = new PayPalBillingAddress
        {
            AddressLine1 = AddressLine1 ?? AddressLine1Snake,
            AddressLine2 = AddressLine2 ?? AddressLine2Snake,
            AdminArea2 = AdminArea2 ?? City ?? AdminArea2Snake,
            AdminArea1 = AdminArea1 ?? State ?? AdminArea1Snake,
            PostalCode = PostalCode ?? PostalCodeSnake,
            CountryCode = CountryCode ?? CountryCodeSnake
        };

        if (result.AddressLine1 is null
            && result.AddressLine2 is null
            && result.AdminArea2 is null
            && result.AdminArea1 is null
            && result.PostalCode is null
            && result.CountryCode is null)
        {
            return null;
        }

        return result;
    }
}

public class CardDetailsRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public bool HasCardData()
    {
        return Name is not null
            || CardholderName is not null
            || Number is not null
            || CardNumber is not null
            || Expiry is not null
            || SecurityCode is not null
            || Cvv is not null
            || Cvc is not null
            || BillingAddress is not null;
    }

    public PayPalCardDetails? ToPayPalCardDetails()
    {
        if (!HasCardData())
        {
            return null;
        }

        return new PayPalCardDetails
        {
            Name = Name ?? CardholderName ?? string.Empty,
            Number = Number ?? CardNumber ?? string.Empty,
            Expiry = Expiry ?? string.Empty,
            SecurityCode = SecurityCode ?? Cvv ?? Cvc ?? string.Empty,
            BillingAddress = BillingAddress?.ToPayPalBillingAddress()
        };
    }
}
