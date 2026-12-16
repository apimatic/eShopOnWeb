using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public bool HasAnyValue()
    {
        return !string.IsNullOrWhiteSpace(AddressLine1)
            || !string.IsNullOrWhiteSpace(AddressLine2)
            || !string.IsNullOrWhiteSpace(City)
            || !string.IsNullOrWhiteSpace(State)
            || !string.IsNullOrWhiteSpace(PostalCode)
            || !string.IsNullOrWhiteSpace(ZipCode)
            || !string.IsNullOrWhiteSpace(CountryCode)
            || !string.IsNullOrWhiteSpace(Country);
    }

    public BillingAddressInput ToInput()
    {
        return new BillingAddressInput
        {
            AddressLine1 = AddressLine1,
            AddressLine2 = AddressLine2,
            City = City,
            State = State,
            PostalCode = PostalCode ?? ZipCode,
            CountryCode = CountryCode ?? Country
        };
    }
}

public class CardRequest : BaseRequest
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

    public bool HasAnyCardDetails()
    {
        return !string.IsNullOrWhiteSpace(Number)
            || !string.IsNullOrWhiteSpace(CardNumber)
            || !string.IsNullOrWhiteSpace(Expiry)
            || !string.IsNullOrWhiteSpace(Expiration)
            || !string.IsNullOrWhiteSpace(SecurityCode)
            || !string.IsNullOrWhiteSpace(Cvv)
            || !string.IsNullOrWhiteSpace(Cvc);
    }

    public CardInput ToCardInput()
    {
        return new CardInput
        {
            Name = CardholderName ?? Name,
            Number = CardNumber ?? Number,
            Expiry = Expiration ?? Expiry,
            SecurityCode = SecurityCode ?? Cvv ?? Cvc,
            BillingAddress = BillingAddress?.HasAnyValue() == true ? BillingAddress.ToInput() : null
        };
    }
}
