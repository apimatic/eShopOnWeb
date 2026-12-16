using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CardInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class NormalizedCard
{
    public string Number { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Last4 { get; init; } = string.Empty;
    public BillingAddressInput BillingAddress { get; init; } = new();
}

public static class CardInputNormalizer
{
    public static NormalizedCard Normalize(CardInput? card, CardInput? flatFallback = null)
    {
        if (card is null && flatFallback is null)
        {
            throw new Errors.AppValidationException("Card details are required when paymentMethodId is not supplied.");
        }

        var number = FirstNonEmpty(card?.Number, flatFallback?.Number);
        var expiry = FirstNonEmpty(card?.Expiry, flatFallback?.Expiry);
        var securityCode = FirstNonEmpty(card?.SecurityCode, card?.Cvv, flatFallback?.SecurityCode, flatFallback?.Cvv);
        var name = FirstNonEmpty(card?.Name, card?.CardholderName, flatFallback?.Name, flatFallback?.CardholderName);
        var billing = card?.BillingAddress ?? flatFallback?.BillingAddress;

        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
        {
            throw new Errors.AppValidationException("A valid card number with 13 to 19 digits is required.");
        }

        var normalizedExpiry = NormalizeExpiry(expiry);
        var normalizedCvv = new string((securityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (normalizedCvv.Length is < 3 or > 4)
        {
            throw new Errors.AppValidationException("A valid 3 or 4 digit card security code is required.");
        }

        var normalizedName = string.IsNullOrWhiteSpace(name) ? "Card Holder" : name.Trim();
        var normalizedBilling = NormalizeBilling(billing);

        return new NormalizedCard
        {
            Number = digits,
            Expiry = normalizedExpiry,
            SecurityCode = normalizedCvv,
            Name = normalizedName,
            Last4 = digits[^4..],
            BillingAddress = normalizedBilling
        };
    }

    public static BillingAddressInput NormalizeBilling(BillingAddressInput? input)
    {
        return new BillingAddressInput
        {
            AddressLine1 = FirstNonEmpty(input?.AddressLine1, input?.Street) ?? "1 Main St",
            AddressLine2 = input?.AddressLine2,
            AdminArea2 = FirstNonEmpty(input?.AdminArea2, input?.City) ?? "San Jose",
            AdminArea1 = FirstNonEmpty(input?.AdminArea1, input?.State) ?? "CA",
            PostalCode = FirstNonEmpty(input?.PostalCode, input?.ZipCode) ?? "95131",
            CountryCode = (FirstNonEmpty(input?.CountryCode, input?.Country) ?? "US").ToUpperInvariant()
        };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(value))
        {
            throw new Errors.AppValidationException("Card expiry is required in YYYY-MM or MM/YY format.");
        }

        value = value.Replace('/', '-').Replace(" ", string.Empty);
        var parts = value.Split('-', StringSplitOptions.RemoveEmptyEntries);
        int year;
        int month;
        if (parts.Length == 2 && parts[0].Length == 4)
        {
            if (!int.TryParse(parts[0], out year) || !int.TryParse(parts[1], out month)) throw InvalidExpiry();
        }
        else if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], out month) || !int.TryParse(parts[1], out var shortYear)) throw InvalidExpiry();
            year = shortYear < 100 ? 2000 + shortYear : shortYear;
        }
        else
        {
            throw InvalidExpiry();
        }

        if (month is < 1 or > 12 || year < 2000 || year > 2100) throw InvalidExpiry();
        var normalized = $"{year:D4}-{month:D2}";
        var endOfMonth = new DateTimeOffset(year, month, DateTime.DaysInMonth(year, month), 23, 59, 59, TimeSpan.Zero);
        if (endOfMonth < DateTimeOffset.UtcNow)
        {
            throw new Errors.AppValidationException("Card expiry must be in the future.");
        }

        return normalized;
    }

    private static Errors.AppValidationException InvalidExpiry() =>
        new("Card expiry must be in YYYY-MM or MM/YY format.");

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
