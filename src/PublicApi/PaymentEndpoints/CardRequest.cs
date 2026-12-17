using System.Linq;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class AddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public BillingAddressInput ToInput()
    {
        return new BillingAddressInput
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, Line1, Street),
            AddressLine2 = FirstNonEmpty(AddressLine2, Line2),
            City = FirstNonEmpty(City, AdminArea2),
            State = FirstNonEmpty(State, AdminArea1),
            PostalCode = FirstNonEmpty(PostalCode, ZipCode, Zip),
            CountryCode = FirstNonEmpty(CountryCode, Country)
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class CardRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryMonth { get; set; }
    public string? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public AddressRequest? BillingAddress { get; set; }

    public bool HasCardData()
    {
        return !string.IsNullOrWhiteSpace(Number)
               || !string.IsNullOrWhiteSpace(CardNumber)
               || !string.IsNullOrWhiteSpace(Expiry)
               || !string.IsNullOrWhiteSpace(Expiration)
               || !string.IsNullOrWhiteSpace(SecurityCode)
               || !string.IsNullOrWhiteSpace(Cvv)
               || !string.IsNullOrWhiteSpace(Cvc)
               || !string.IsNullOrWhiteSpace(Name)
               || !string.IsNullOrWhiteSpace(CardholderName)
               || BillingAddress != null;
    }

    public CardDetailsInput ToInput()
    {
        var expiry = FirstNonEmpty(Expiry, Expiration);
        if (string.IsNullOrWhiteSpace(expiry)
            && !string.IsNullOrWhiteSpace(ExpiryMonth)
            && !string.IsNullOrWhiteSpace(ExpiryYear))
        {
            var month = int.TryParse(ExpiryMonth, out var m) ? m : 0;
            var year = int.TryParse(ExpiryYear, out var y) ? y : 0;
            if (year < 100)
            {
                year += 2000;
            }
            if (month is >= 1 and <= 12 && year > 0)
            {
                expiry = $"{year:0000}-{month:00}";
            }
        }

        return new CardDetailsInput
        {
            Number = FirstNonEmpty(Number, CardNumber),
            Expiry = expiry,
            SecurityCode = FirstNonEmpty(SecurityCode, Cvv, Cvc),
            Name = FirstNonEmpty(Name, CardholderName),
            BillingAddress = BillingAddress?.ToInput()
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}

public class SavePaymentMethodRequest : CardRequest
{
    public CardRequest? Card { get; set; }
    public string? IdempotencyKey { get; set; }

    public CardDetailsInput? ResolveCard()
    {
        if (Card != null)
        {
            return Card.ToInput();
        }
        return HasCardData() ? ToInput() : null;
    }
}

