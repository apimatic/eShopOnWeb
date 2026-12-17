using System;
using System.Globalization;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PaymentInputNormalizer
{
    public static CardDetailsInput NormalizeCard(CardDetailsInput input)
    {
        var number = new string(input.Number.Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19)
        {
            throw new PaymentException(400, "Card number must contain 13 to 19 digits.", "invalid_card_number");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        var securityCode = new string(input.SecurityCode.Where(char.IsDigit).ToArray());
        if (securityCode.Length is < 3 or > 4)
        {
            throw new PaymentException(400, "Card security code must contain 3 or 4 digits.", "invalid_card_security_code");
        }

        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentException(400, "Cardholder name is required.", "invalid_cardholder_name");
        }

        var brand = ResolveBrand(input.Brand, number);
        return input with
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            Brand = brand
        };
    }

    public static string NormalizeExpiry(string? expiry)
    {
        var value = expiry?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentException(400, "Card expiry is required.", "invalid_card_expiry");
        }

        value = value.Replace(" ", string.Empty);
        if (DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ym))
        {
            return ym.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        if (DateTime.TryParseExact(value, "MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out ym))
        {
            return ym.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        if (DateTime.TryParseExact(value, "MM/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out ym))
        {
            var year = 2000 + (ym.Year % 100);
            var normalized = new DateTime(year, ym.Month, 1);
            return normalized.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        if (DateTime.TryParseExact(value, "yyyy/MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out ym))
        {
            return ym.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        throw new PaymentException(400, "Card expiry must be in YYYY-MM format.", "invalid_card_expiry");
    }

    public static string InferBrand(string number)
    {
        if (number.StartsWith('4'))
        {
            return "VISA";
        }

        if (number.StartsWith('5') || number.StartsWith("22") || number.StartsWith("23") || number.StartsWith("24") || number.StartsWith("25") || number.StartsWith("26") || number.StartsWith("27"))
        {
            return "MASTERCARD";
        }

        if (number.StartsWith("34") || number.StartsWith("37"))
        {
            return "AMEX";
        }

        if (number.StartsWith('6'))
        {
            return "DISCOVER";
        }

        return "UNKNOWN";
    }

    private static string ResolveBrand(string? requestedBrand, string number)
    {
        if (!string.IsNullOrWhiteSpace(requestedBrand))
        {
            var normalized = requestedBrand.Trim().Replace(" ", string.Empty).Replace("_", string.Empty).ToUpperInvariant();
            return normalized switch
            {
                "VISA" => "VISA",
                "MASTERCARD" or "MASTER" => "MASTERCARD",
                "AMEX" or "AMERICANEXPRESS" => "AMEX",
                "DISCOVER" => "DISCOVER",
                _ => InferBrand(number)
            };
        }

        return InferBrand(number);
    }
}
