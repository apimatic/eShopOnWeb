using System.Globalization;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public sealed class BillingAddressRequestDto
{
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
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
            AddressLine1 = FirstNonEmpty(AddressLine1, Street),
            AddressLine2 = FirstNonEmpty(AddressLine2),
            City = FirstNonEmpty(City, AdminArea2),
            State = FirstNonEmpty(State, AdminArea1),
            PostalCode = FirstNonEmpty(PostalCode, ZipCode, Zip),
            CountryCode = FirstNonEmpty(CountryCode, Country)
        };
    }

    internal static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}

public sealed class CardRequestDto
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequestDto? BillingAddress { get; set; }

    public PaymentCardInput ToInput()
    {
        return new PaymentCardInput
        {
            Number = FirstNonEmpty(Number, CardNumber),
            Expiry = FirstNonEmpty(Expiry, ExpiryDate),
            SecurityCode = FirstNonEmpty(SecurityCode, Cvc, Cvv),
            Name = FirstNonEmpty(Name, CardholderName),
            BillingAddress = BillingAddress?.ToInput()
        };
    }

    public bool HasCardData()
    {
        return !string.IsNullOrWhiteSpace(FirstNonEmpty(Number, CardNumber, Expiry, ExpiryDate, SecurityCode, Cvc, Cvv));
    }

    internal static string? FirstNonEmpty(params string?[] values)
    {
        return BillingAddressRequestDto.FirstNonEmpty(values);
    }
}

public class CardDetailsRequest : BaseRequest
{
    public CardRequestDto? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequestDto? BillingAddress { get; set; }

    public bool HasCardData()
    {
        return Card?.HasCardData() == true ||
               !string.IsNullOrWhiteSpace(FirstNonEmpty(Number, CardNumber, Expiry, ExpiryDate, SecurityCode, Cvc, Cvv));
    }

    public PaymentCardInput ToCardInput()
    {
        return new PaymentCardInput
        {
            Number = FirstNonEmpty(Card?.Number, Card?.CardNumber, Number, CardNumber),
            Expiry = FirstNonEmpty(Card?.Expiry, Card?.ExpiryDate, Expiry, ExpiryDate),
            SecurityCode = FirstNonEmpty(Card?.SecurityCode, Card?.Cvc, Card?.Cvv, SecurityCode, Cvc, Cvv),
            Name = FirstNonEmpty(Card?.Name, Card?.CardholderName, Name, CardholderName),
            BillingAddress = (Card?.BillingAddress ?? BillingAddress)?.ToInput()
        };
    }

    internal static string? FirstNonEmpty(params string?[] values)
    {
        return BillingAddressRequestDto.FirstNonEmpty(values);
    }
}

public static class JsonRequestHelpers
{
    public static int? ParseOptionalInt(JsonElement? element, string fieldName)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.Value.ValueKind == JsonValueKind.Number && element.Value.TryGetInt32(out var number))
        {
            return number;
        }

        if (element.Value.ValueKind == JsonValueKind.String &&
            int.TryParse(element.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new PaymentOperationException(400, "INVALID_IDENTIFIER", $"{fieldName} must be an integer.");
    }

    public static decimal? ParseOptionalDecimal(JsonElement? element, string fieldName)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.Value.ValueKind == JsonValueKind.Number && element.Value.TryGetDecimal(out var number))
        {
            return number;
        }

        if (element.Value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(element.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new PaymentOperationException(400, "INVALID_AMOUNT", $"{fieldName} must be a decimal number.");
    }
}
