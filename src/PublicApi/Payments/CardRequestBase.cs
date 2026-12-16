using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
    public string? Zip { get; set; }

    public PayPalAddress ToPayPalAddress()
    {
        return new PayPalAddress
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, Street),
            AddressLine2 = AddressLine2,
            AdminArea1 = FirstNonEmpty(AdminArea1, State),
            AdminArea2 = FirstNonEmpty(AdminArea2, City),
            PostalCode = FirstNonEmpty(PostalCode, ZipCode, Zip),
            CountryCode = FirstNonEmpty(CountryCode, Country) ?? "US"
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class CardDetailsInput
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public abstract class CardRequestBase : BaseRequest
{
    public CardDetailsInput? Card { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public PayPalCardDetails? ResolveCard()
    {
        var nested = Card;
        var number = FirstNonEmpty(nested?.CardNumber, nested?.Number, CardNumber, Number);
        var expiry = FirstNonEmpty(nested?.Expiry, nested?.ExpiryDate, nested?.Expiration, nested?.ExpirationDate, Expiry, ExpiryDate, Expiration, ExpirationDate);
        var securityCode = FirstNonEmpty(nested?.Cvv, nested?.Cvc, nested?.SecurityCode, Cvv, Cvc, SecurityCode);
        var name = FirstNonEmpty(nested?.CardholderName, nested?.Name, CardholderName, Name);
        var billingAddress = nested?.BillingAddress ?? BillingAddress;

        if (number is null && expiry is null && securityCode is null && name is null)
        {
            return null;
        }

        return new PayPalCardDetails
        {
            Number = number ?? string.Empty,
            Expiry = expiry ?? string.Empty,
            SecurityCode = securityCode,
            Name = name ?? string.Empty,
            BillingAddress = billingAddress?.ToPayPalAddress()
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}
