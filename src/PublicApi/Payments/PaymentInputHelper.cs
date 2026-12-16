using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

internal static class PaymentInputHelper
{
    private static readonly Regex DigitsOnly = new("^[0-9]+$", RegexOptions.Compiled);

    public static PayPalCardDetails ToPayPalCard(CardInput? input)
    {
        if (input is null)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Card details are required.");
        }

        var name = input.ResolveName();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Cardholder name is required.");
        }

        var number = input.ResolveNumber();
        if (string.IsNullOrWhiteSpace(number) || number.Length < 13 || number.Length > 19 || !DigitsOnly.IsMatch(number))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "A valid card number is required.");
        }

        var expiry = NormalizeExpiry(input.ResolveExpiry());
        var securityCode = input.ResolveSecurityCode();
        if (string.IsNullOrWhiteSpace(securityCode) || securityCode.Length < 3 || securityCode.Length > 4 || !DigitsOnly.IsMatch(securityCode))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "A valid card security code is required.");
        }

        return new PayPalCardDetails
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = ResolveBillingAddress(input.BillingAddress)
        };
    }

    public static PayPalBillingAddress ResolveBillingAddress(CardBillingAddressInput? input)
    {
        var country = FirstNonEmpty(input?.CountryCode, input?.Country) ?? "US";
        if (country.Length != 2)
        {
            country = country.ToUpperInvariant() switch
            {
                "UNITED STATES" or "USA" or "UNITED STATES OF AMERICA" => "US",
                "UNITED KINGDOM" or "GREAT BRITAIN" or "UK" => "GB",
                "CANADA" => "CA",
                "AUSTRALIA" => "AU",
                _ => country
            };
        }

        return new PayPalBillingAddress
        {
            AddressLine1 = FirstNonEmpty(input?.AddressLine1, input?.Street) ?? "123 Main St",
            AddressLine2 = FirstNonEmpty(input?.AddressLine2),
            AdminArea2 = FirstNonEmpty(input?.AdminArea2, input?.City) ?? "San Jose",
            AdminArea1 = FirstNonEmpty(input?.AdminArea1, input?.State) ?? "CA",
            PostalCode = FirstNonEmpty(input?.PostalCode, input?.ZipCode) ?? "95131",
            CountryCode = country.ToUpperInvariant()
        };
    }

    public static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Card expiry is required.");
        }

        var value = expiry.Trim();
        Match match;
        string year;
        string month;

        match = Regex.Match(value, @"^(?<y>\d{4})-(?<m>\d{1,2})$");
        if (match.Success)
        {
            year = match.Groups["y"].Value;
            month = match.Groups["m"].Value;
        }
        else if ((match = Regex.Match(value, @"^(?<m>\d{1,2})/(?<y>\d{4})$")).Success)
        {
            month = match.Groups["m"].Value;
            year = match.Groups["y"].Value;
        }
        else if ((match = Regex.Match(value, @"^(?<m>\d{1,2})/(?<y>\d{2})$")).Success)
        {
            month = match.Groups["m"].Value;
            year = "20" + match.Groups["y"].Value;
        }
        else if ((match = Regex.Match(value, @"^(?<m>\d{1,2})-(?<y>\d{4})$")).Success)
        {
            month = match.Groups["m"].Value;
            year = match.Groups["y"].Value;
        }
        else if ((match = Regex.Match(value, @"^(?<y>\d{4})(?<m>\d{2})$")).Success)
        {
            year = match.Groups["y"].Value;
            month = match.Groups["m"].Value;
        }
        else
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Card expiry must be a valid future expiry date in YYYY-MM format.");
        }

        if (!int.TryParse(month, out var monthNumber) || monthNumber < 1 || monthNumber > 12)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Card expiry month is invalid.");
        }

        return $"{year}-{monthNumber:00}";
    }

    public static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}
