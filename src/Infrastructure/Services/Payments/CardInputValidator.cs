using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Services.Payments;

internal static class CardInputValidator
{
    public static PayPalCardDetails Normalize(PayPalCardDetails input)
    {
        if (input is null)
        {
            throw new PaymentOperationException(400, "CARD_DETAILS_REQUIRED", "Card details are required.");
        }

        var digits = new string((input.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "A valid card number is required.");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new PaymentOperationException(400, "INVALID_CARDHOLDER_NAME", "The cardholder name is required.");
        }

        if (!string.IsNullOrWhiteSpace(input.SecurityCode))
        {
            var cvv = input.SecurityCode.Trim();
            if (cvv.Length < 3 || cvv.Length > 4 || !cvv.All(char.IsDigit))
            {
                throw new PaymentOperationException(400, "INVALID_SECURITY_CODE", "A valid card security code is required.");
            }
            input = new PayPalCardDetails
            {
                Number = digits,
                Expiry = expiry,
                SecurityCode = cvv,
                Name = input.Name.Trim(),
                BillingAddress = NormalizeAddress(input.BillingAddress)
            };
            return input;
        }

        return new PayPalCardDetails
        {
            Number = digits,
            Expiry = expiry,
            SecurityCode = null,
            Name = input.Name.Trim(),
            BillingAddress = NormalizeAddress(input.BillingAddress)
        };
    }

    public static string NormalizeExpiry(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_EXPIRY", "The card expiry date is required in YYYY-MM format.");
        }

        string? year = null;
        string? month = null;

        if (Regex.IsMatch(value, @"^\d{4}-\d{1,2}$"))
        {
            var parts = value.Split('-');
            year = parts[0];
            month = parts[1];
        }
        else if (Regex.IsMatch(value, @"^\d{4}/\d{1,2}$"))
        {
            var parts = value.Split('/');
            year = parts[0];
            month = parts[1];
        }
        else if (Regex.IsMatch(value, @"^\d{1,2}/\d{4}$"))
        {
            var parts = value.Split('/');
            month = parts[0];
            year = parts[1];
        }
        else if (Regex.IsMatch(value, @"^\d{1,2}-\d{4}$"))
        {
            var parts = value.Split('-');
            month = parts[0];
            year = parts[1];
        }
        else if (Regex.IsMatch(value, @"^\d{1,2}/\d{2}$"))
        {
            var parts = value.Split('/');
            month = parts[0];
            year = "20" + parts[1];
        }
        else if (Regex.IsMatch(value, @"^\d{4}$"))
        {
            month = value.Substring(0, 2);
            year = "20" + value.Substring(2, 2);
        }

        if (year is null || month is null || !int.TryParse(year, out var yearNumber) || !int.TryParse(month, out var monthNumber)
            || monthNumber < 1 || monthNumber > 12)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_EXPIRY", "The card expiry date must be a valid future date in YYYY-MM format.");
        }

        return $"{yearNumber:D4}-{monthNumber:D2}";
    }

    public static string DetectBrand(string digits)
    {
        if (digits.StartsWith("4", StringComparison.Ordinal))
        {
            return "VISA";
        }
        if (digits.StartsWith("5", StringComparison.Ordinal) || digits.StartsWith("2", StringComparison.Ordinal))
        {
            return "MASTERCARD";
        }
        if (digits.StartsWith("34", StringComparison.Ordinal) || digits.StartsWith("37", StringComparison.Ordinal))
        {
            return "AMEX";
        }
        if (digits.StartsWith("6", StringComparison.Ordinal))
        {
            return "DISCOVER";
        }
        return "CARD";
    }

    public static string Last4(string digits)
    {
        return digits.Length <= 4 ? digits : digits.Substring(digits.Length - 4);
    }

    private static PayPalAddress NormalizeAddress(PayPalAddress? address)
    {
        if (address is null)
        {
            return new PayPalAddress { CountryCode = "US" };
        }

        var country = (address.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
        if (country.Length != 2)
        {
            country = country switch
            {
                "USA" or "UNITED STATES" or "UNITED STATES OF AMERICA" => "US",
                "UNITED KINGDOM" or "UK" or "GREAT BRITAIN" => "GB",
                "CANADA" => "CA",
                _ => "US"
            };
        }

        return new PayPalAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? null : address.AddressLine1.Trim(),
            AddressLine2 = string.IsNullOrWhiteSpace(address.AddressLine2) ? null : address.AddressLine2.Trim(),
            AdminArea1 = string.IsNullOrWhiteSpace(address.AdminArea1) ? null : address.AdminArea1.Trim(),
            AdminArea2 = string.IsNullOrWhiteSpace(address.AdminArea2) ? null : address.AdminArea2.Trim(),
            PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? null : address.PostalCode.Trim(),
            CountryCode = country
        };
    }
}
