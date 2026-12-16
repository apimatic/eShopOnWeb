using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CardAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    public string? AddressLine2 { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }

    public string? ResolveLine1() => First(Street, AddressLine1, AddressLine1Snake);
    public string? ResolveLine2() => First(AddressLine2, AddressLine2Snake);
    public string? ResolveCity() => First(City, AdminArea2, AdminArea2Snake);
    public string? ResolveState() => First(State, AdminArea1, AdminArea1Snake);
    public string? ResolvePostalCode() => First(ZipCode, PostalCode, PostalCodeSnake);
    public string? ResolveCountryCode() => First(CountryCode, CountryCodeSnake, Country);

    private static string? First(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class CardDetailsRequest : BaseRequest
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

    public bool HasCardFields()
    {
        return !string.IsNullOrWhiteSpace(Number)
            || !string.IsNullOrWhiteSpace(CardNumber)
            || !string.IsNullOrWhiteSpace(Expiry)
            || !string.IsNullOrWhiteSpace(Expiration)
            || !string.IsNullOrWhiteSpace(SecurityCode)
            || !string.IsNullOrWhiteSpace(Cvv)
            || !string.IsNullOrWhiteSpace(Cvc)
            || BillingAddress is not null;
    }

    public PayPalCardDetails ToDomain()
    {
        return new PayPalCardDetails
        {
            Name = First(Name, CardholderName) ?? string.Empty,
            Number = First(Number, CardNumber) ?? string.Empty,
            Expiry = First(Expiry, Expiration) ?? string.Empty,
            SecurityCode = First(SecurityCode, Cvv, Cvc) ?? string.Empty,
            AddressLine1 = BillingAddress?.ResolveLine1(),
            AddressLine2 = BillingAddress?.ResolveLine2(),
            City = BillingAddress?.ResolveCity(),
            State = BillingAddress?.ResolveState(),
            PostalCode = BillingAddress?.ResolvePostalCode(),
            CountryCode = BillingAddress?.ResolveCountryCode()
        };
    }

    private static string? First(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class AddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }

    public AddressInput ToDomain()
    {
        return new AddressInput
        {
            Street = First(Street, AddressLine1, AddressLine1Snake),
            City = First(City, AdminArea2, AdminArea2Snake),
            State = First(State, AdminArea1, AdminArea1Snake),
            Country = First(Country, CountryCode, CountryCodeSnake),
            ZipCode = First(ZipCode, PostalCode, PostalCodeSnake)
        };
    }

    private static string? First(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}
