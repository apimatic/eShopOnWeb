using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.PayPal;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class NormalizedCard
{
    public string Name { get; init; } = string.Empty;
    public string Number { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public PayPalAddress BillingAddress { get; init; } = new();
}

public static class CardInputValidator
{
    public static NormalizedCard NormalizeAndValidate(PaymentCardInput? card)
    {
        if (card is null)
        {
            throw new PaymentValidationException("Card details are required.");
        }

        var number = Regex.Replace(card.Number ?? string.Empty, @"[\s-]", string.Empty);
        if (!Regex.IsMatch(number, @"^[0-9]{13,19}$"))
        {
            throw new PaymentValidationException("Card number must contain 13 to 19 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.Name) ? "eShop Shopper" : card.Name.Trim();
        if (name.Length > 300)
        {
            throw new PaymentValidationException("Cardholder name is too long.");
        }

        var expiry = NormalizeExpiry(card.Expiry);

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (!Regex.IsMatch(securityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentValidationException("Card security code must be 3 or 4 digits.");
        }

        var billing = NormalizeAddress(card.BillingAddress);

        return new NormalizedCard
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billing
        };
    }

    private static string NormalizeExpiry(string? rawExpiry)
    {
        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            throw new PaymentValidationException("Card expiry is required.");
        }

        var expiry = rawExpiry.Trim();
        if (Regex.IsMatch(expiry, @"^[0-9]{4}-(0[1-9]|1[0-2])$"))
        {
            return expiry;
        }

        var slashMatch = Regex.Match(expiry, @"^(0?[1-9]|1[0-2])/([0-9]{2}|[0-9]{4})$");
        if (slashMatch.Success)
        {
            var month = int.Parse(slashMatch.Groups[1].Value).ToString("00");
            var year = slashMatch.Groups[2].Value;
            if (year.Length == 2)
            {
                year = "20" + year;
            }
            return $"{year}-{month}";
        }

        throw new PaymentValidationException("Card expiry must be in YYYY-MM format (or MM/YY / MM/YYYY).");
    }

    private static PayPalAddress NormalizeAddress(PaymentAddressInput? input)
    {
        return new PayPalAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(input?.AddressLine1) ? "1 Main St" : input!.AddressLine1!.Trim(),
            AddressLine2 = string.IsNullOrWhiteSpace(input?.AddressLine2) ? null : input!.AddressLine2!.Trim(),
            AdminArea1 = string.IsNullOrWhiteSpace(input?.AdminArea1) ? "CA" : input!.AdminArea1!.Trim(),
            AdminArea2 = string.IsNullOrWhiteSpace(input?.AdminArea2) ? "San Jose" : input!.AdminArea2!.Trim(),
            PostalCode = string.IsNullOrWhiteSpace(input?.PostalCode) ? "95131" : input!.PostalCode!.Trim(),
            CountryCode = string.IsNullOrWhiteSpace(input?.CountryCode) ? "US" : input!.CountryCode!.Trim().ToUpperInvariant()
        };
    }

    public static string MaskedLast4(string number)
    {
        if (number.Length <= 4)
        {
            return number;
        }
        return number.Substring(number.Length - 4);
    }
}
