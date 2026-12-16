using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointHelpers
{
    public static string GetShopperId(ClaimsPrincipal user)
    {
        var identity = user?.Identity;
        if (identity == null || !identity.IsAuthenticated)
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        var principal = user!;
        var value = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub")
                    ?? principal.FindFirstValue(ClaimTypes.Name)
                    ?? principal.FindFirstValue("name")
                    ?? principal.FindFirstValue("preferred_username");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentValidationException("Authenticated shopper identity was not present in the token.");
        }
        return value;
    }

    public static CardDetails ParseCard(PayOrderRequest request)
    {
        var nested = request.Card ?? request.CardDetails ?? request.PaymentSource?.Card;
        if (nested != null)
        {
            return ParseCard(nested);
        }

        var flat = new CardDetailsInput
        {
            CardNumber = request.CardNumber,
            Number = request.Number,
            Expiry = request.Expiry,
            ExpiryMonth = request.ExpiryMonth,
            ExpiryYear = request.ExpiryYear,
            SecurityCode = request.SecurityCode,
            Cvv = request.Cvv,
            Cvc = request.Cvc,
            CardholderName = request.CardholderName,
            Name = request.Name,
            BillingAddress = request.BillingAddress
        };
        return ParseCard(flat);
    }

    public static CardDetails ParseCard(CardDetailsInput input)
    {
        var rawNumber = FirstNonEmpty(input.CardNumber, input.Number, input.CardNumberSnake);
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            throw new PaymentValidationException("Card number is required.");
        }
        var number = Regex.Replace(rawNumber, @"\s|-", string.Empty);
        if (!Regex.IsMatch(number, @"^\d{13,19}$"))
        {
            throw new PaymentValidationException("Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(input);
        var securityCode = FirstNonEmpty(input.SecurityCode, input.Cvv, input.Cvc, input.SecurityCodeSnake);
        if (!string.IsNullOrWhiteSpace(securityCode))
        {
            securityCode = Regex.Replace(securityCode, @"\s", string.Empty);
            if (!Regex.IsMatch(securityCode, @"^\d{3,4}$"))
            {
                throw new PaymentValidationException("Security code must be 3 or 4 digits.");
            }
        }

        var cardholderName = FirstNonEmpty(input.CardholderName, input.Name, input.CardholderNameSnake);
        if (string.IsNullOrWhiteSpace(cardholderName))
        {
            cardholderName = "eShop Shopper";
        }

        return new CardDetails(number, expiry, securityCode, cardholderName, ParseAddress(input.BillingAddress ?? input.BillingAddressSnake));
    }

    private static string NormalizeExpiry(CardDetailsInput input)
    {
        var raw = FirstNonEmpty(input.Expiry, input.Expiration);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            raw = raw.Trim();
            if (Regex.IsMatch(raw, @"^\d{4}-\d{2}$"))
            {
                return raw;
            }
            var slash = Regex.Match(raw, @"^(\d{1,2})\s*/\s*(\d{2,4})$");
            if (slash.Success)
            {
                var month = int.Parse(slash.Groups[1].Value, CultureInfo.InvariantCulture);
                var year = int.Parse(slash.Groups[2].Value, CultureInfo.InvariantCulture);
                if (year < 100)
                {
                    year += 2000;
                }
                return FormatExpiry(month, year);
            }
            var compact = Regex.Match(raw, @"^(\d{2})(\d{2})$");
            if (compact.Success)
            {
                var month = int.Parse(compact.Groups[1].Value, CultureInfo.InvariantCulture);
                var year = 2000 + int.Parse(compact.Groups[2].Value, CultureInfo.InvariantCulture);
                return FormatExpiry(month, year);
            }
            throw new PaymentValidationException("Expiry must be in YYYY-MM format.");
        }

        var monthRaw = FirstNonEmpty(input.ExpiryMonth, input.ExpMonth);
        var yearRaw = FirstNonEmpty(input.ExpiryYear, input.ExpYear);
        if (!string.IsNullOrWhiteSpace(monthRaw) && !string.IsNullOrWhiteSpace(yearRaw))
        {
            if (!int.TryParse(monthRaw, out var month) || !int.TryParse(yearRaw, out var year))
            {
                throw new PaymentValidationException("Expiry month and year must be numeric.");
            }
            if (year < 100)
            {
                year += 2000;
            }
            return FormatExpiry(month, year);
        }

        throw new PaymentValidationException("Card expiry is required in YYYY-MM format.");
    }

    private static string FormatExpiry(int month, int year)
    {
        if (month < 1 || month > 12 || year < 2000)
        {
            throw new PaymentValidationException("Card expiry is invalid.");
        }
        return $"{year:D4}-{month:D2}";
    }

    public static PayPalAddress ParseAddress(BillingAddressInput? input)
    {
        var country = FirstNonEmpty(input?.CountryCode, input?.Country, input?.CountryCodeSnake);
        if (string.IsNullOrWhiteSpace(country))
        {
            country = "US";
        }
        country = country.Trim().ToUpperInvariant();
        if (country.Equals("UNITED STATES", StringComparison.OrdinalIgnoreCase) ||
            country.Equals("USA", StringComparison.OrdinalIgnoreCase))
        {
            country = "US";
        }

        var line1 = FirstNonEmpty(input?.AddressLine1, input?.Line1, input?.Street, input?.AddressLine1Snake);
        var line2 = FirstNonEmpty(input?.AddressLine2, input?.Line2, input?.AddressLine2Snake);
        var city = FirstNonEmpty(input?.City, input?.AdminArea2, input?.AdminArea2Snake);
        var state = FirstNonEmpty(input?.State, input?.AdminArea1, input?.AdminArea1Snake);
        var postal = FirstNonEmpty(input?.PostalCode, input?.ZipCode, input?.Zip, input?.PostalCodeSnake);

        return new PayPalAddress(
            country,
            string.IsNullOrWhiteSpace(line1) ? "1 Main St" : line1,
            string.IsNullOrWhiteSpace(line2) ? null : line2,
            string.IsNullOrWhiteSpace(city) ? "San Jose" : city,
            string.IsNullOrWhiteSpace(state) ? "CA" : state,
            string.IsNullOrWhiteSpace(postal) ? "95131" : postal);
    }

    public static Address ParseShippingAddress(BillingAddressInput? input)
    {
        var payPal = ParseAddress(input);
        return new Address(
            payPal.AddressLine1 ?? "1 Main St",
            payPal.City ?? "San Jose",
            payPal.State ?? "CA",
            payPal.CountryCode,
            payPal.PostalCode ?? "95131");
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}
