using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentRequestParser
{
    public static List<OrderLineModel> ParseOrderLines(CreateOrderRequest request)
    {
        var sourceItems = request.Items ?? request.OrderItems ?? request.Cart ?? request.CatalogItems;
        var lines = new List<OrderLineModel>();

        if (sourceItems != null)
        {
            foreach (var item in sourceItems)
            {
                var catalogItemId = item.CatalogItemId ?? item.ItemId ?? item.ProductId ?? item.Id;
                if (!catalogItemId.HasValue || catalogItemId.Value <= 0)
                {
                    throw new PaymentValidationException("Every order item must include a valid catalog item id.");
                }

                var quantity = item.Quantity ?? item.Qty ?? item.Units ?? 1;
                lines.Add(new OrderLineModel(catalogItemId.Value, quantity));
            }
        }

        if (request.CatalogItemIds != null)
        {
            for (var i = 0; i < request.CatalogItemIds.Count; i++)
            {
                var quantity = request.Quantities != null && i < request.Quantities.Count
                    ? request.Quantities[i]
                    : (request.Quantity ?? 1);
                lines.Add(new OrderLineModel(request.CatalogItemIds[i], quantity));
            }
        }

        if (request.CatalogItemId.HasValue)
        {
            lines.Add(new OrderLineModel(request.CatalogItemId.Value, request.Quantity ?? 1));
        }

        if (lines.Count == 0)
        {
            throw new PaymentValidationException("The order must include at least one catalog item id and quantity.");
        }

        return lines;
    }

    public static Address ParseShippingAddress(ShippingAddressRequest? request)
    {
        var street = FirstNonEmpty(request?.Street, request?.AddressLine1) ?? "2211 N First Street";
        var city = FirstNonEmpty(request?.City, request?.AdminArea2) ?? "San Jose";
        var state = FirstNonEmpty(request?.State, request?.AdminArea1) ?? "CA";
        var country = FirstNonEmpty(request?.CountryCode, request?.Country) ?? "US";
        var zip = FirstNonEmpty(request?.PostalCode, request?.ZipCode) ?? "95131";
        return new Address(street, city, state, country, zip);
    }

    public static PayPalCardDetails ParsePayOrderCard(PayOrderRequest request)
    {
        var card = request.Card;
        return ParseCardDetails(
            card?.Number ?? card?.CardNumber,
            card?.Expiry ?? card?.Expiration ?? card?.ExpiryDate,
            card?.ExpiryMonth,
            card?.ExpiryYear,
            card?.SecurityCode ?? card?.Cvv ?? card?.Cvc,
            card?.Name ?? card?.CardholderName,
            card?.BillingAddress ?? card?.Address,
            request.Number ?? request.CardNumber,
            request.Expiry ?? request.Expiration,
            request.ExpiryMonth,
            request.ExpiryYear,
            request.SecurityCode ?? request.Cvv ?? request.Cvc,
            request.Name ?? request.CardholderName,
            request.BillingAddress,
            requireSecurityCode: false);
    }

    public static PayPalCardDetails ParseSaveCard(SavePaymentMethodRequest request)
    {
        var card = request.Card;
        return ParseCardDetails(
            card?.Number ?? card?.CardNumber,
            card?.Expiry ?? card?.Expiration ?? card?.ExpiryDate,
            card?.ExpiryMonth,
            card?.ExpiryYear,
            card?.SecurityCode ?? card?.Cvv ?? card?.Cvc,
            card?.Name ?? card?.CardholderName,
            card?.BillingAddress ?? card?.Address,
            request.Number ?? request.CardNumber,
            request.Expiry ?? request.Expiration,
            request.ExpiryMonth,
            request.ExpiryYear,
            request.SecurityCode ?? request.Cvv ?? request.Cvc,
            request.Name ?? request.CardholderName,
            request.BillingAddress,
            requireSecurityCode: false);
    }

    public static void ParseSavedCardReference(
        PayOrderRequest request,
        out int? paymentMethodId,
        out string? vaultId)
    {
        paymentMethodId = null;
        vaultId = string.IsNullOrWhiteSpace(request.VaultId) ? null : request.VaultId.Trim();

        var reference = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId;
        if (!reference.HasValue)
        {
            return;
        }

        var value = reference.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numericId))
        {
            paymentMethodId = numericId;
            return;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                paymentMethodId = parsedId;
                return;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                vaultId = text.Trim();
            }
        }
    }

    public static string? ParseIdempotencyKey(RefundOrderRequest request, string? headerValue)
    {
        return FirstNonEmpty(
            request.IdempotencyKey,
            request.Key,
            request.RequestId,
            headerValue);
    }

    public static decimal? ParseRefundAmount(RefundOrderRequest request)
    {
        var element = request.Amount ?? request.RefundAmount ?? request.Value;
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.Number:
                if (value.TryGetDecimal(out var number))
                {
                    return number;
                }
                break;
            case JsonValueKind.String:
                return ParseDecimalString(value.GetString());
            case JsonValueKind.Object:
                if (value.TryGetProperty("value", out var nestedValue))
                {
                    if (nestedValue.ValueKind == JsonValueKind.Number && nestedValue.TryGetDecimal(out var nestedNumber))
                    {
                        return nestedNumber;
                    }

                    if (nestedValue.ValueKind == JsonValueKind.String)
                    {
                        return ParseDecimalString(nestedValue.GetString());
                    }
                }
                break;
        }

        throw new PaymentValidationException("The refund amount must be a positive number.");
    }

    private static decimal? ParseDecimalString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new PaymentValidationException("The refund amount must be a positive number.");
    }

    private static PayPalCardDetails ParseCardDetails(
        string? number,
        string? expiry,
        int? expiryMonth,
        int? expiryYear,
        string? securityCode,
        string? name,
        BillingAddressRequest? billingAddress,
        string? rootNumber,
        string? rootExpiry,
        int? rootExpiryMonth,
        int? rootExpiryYear,
        string? rootSecurityCode,
        string? rootName,
        BillingAddressRequest? rootBillingAddress,
        bool requireSecurityCode)
    {
        var rawNumber = FirstNonEmpty(number, rootNumber);
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            throw new PaymentValidationException("Card number is required.");
        }

        var normalizedNumber = new string(rawNumber.Where(char.IsDigit).ToArray());
        if (normalizedNumber.Length < 13 || normalizedNumber.Length > 19)
        {
            throw new PaymentValidationException("Card number must contain 13 to 19 digits.");
        }

        var normalizedExpiry = NormalizeExpiry(
            FirstNonEmpty(expiry, rootExpiry),
            expiryMonth ?? rootExpiryMonth,
            expiryYear ?? rootExpiryYear);
        if (string.IsNullOrWhiteSpace(normalizedExpiry))
        {
            throw new PaymentValidationException("Card expiry is required in YYYY-MM or MM/YY format.");
        }

        var rawSecurityCode = FirstNonEmpty(securityCode, rootSecurityCode);
        var normalizedSecurityCode = string.IsNullOrWhiteSpace(rawSecurityCode)
            ? string.Empty
            : new string(rawSecurityCode.Where(char.IsDigit).ToArray());
        if (normalizedSecurityCode.Length > 0 && (normalizedSecurityCode.Length < 3 || normalizedSecurityCode.Length > 4))
        {
            throw new PaymentValidationException("Card security code must contain 3 or 4 digits.");
        }

        if (requireSecurityCode && normalizedSecurityCode.Length == 0)
        {
            throw new PaymentValidationException("Card security code is required.");
        }

        var cardholderName = FirstNonEmpty(name, rootName) ?? "Cardholder";
        var address = billingAddress ?? rootBillingAddress;
        var payPalAddress = new PayPalBillingAddress(
            FirstNonEmpty(address?.AddressLine1, address?.Street) ?? "2211 N First Street",
            FirstNonEmpty(address?.AddressLine2),
            FirstNonEmpty(address?.AdminArea1, address?.State) ?? "CA",
            FirstNonEmpty(address?.AdminArea2, address?.City) ?? "San Jose",
            FirstNonEmpty(address?.PostalCode, address?.ZipCode) ?? "95131",
            (FirstNonEmpty(address?.CountryCode, address?.Country) ?? "US").ToUpperInvariant());

        return new PayPalCardDetails(
            normalizedNumber,
            normalizedExpiry,
            normalizedSecurityCode,
            cardholderName,
            payPalAddress);
    }

    private static string? NormalizeExpiry(string? rawExpiry, int? month, int? year)
    {
        if (month.HasValue && year.HasValue)
        {
            return FormatExpiry(year.Value, month.Value);
        }

        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            return null;
        }

        var value = rawExpiry.Trim();

        var yearFirst = Regex.Match(value, @"^(?<year>\d{4})[-/ ](?<month>\d{1,2})$");
        if (yearFirst.Success)
        {
            return FormatExpiry(
                int.Parse(yearFirst.Groups["year"].Value, CultureInfo.InvariantCulture),
                int.Parse(yearFirst.Groups["month"].Value, CultureInfo.InvariantCulture));
        }

        var monthFirst = Regex.Match(value, @"^(?<month>\d{1,2})[-/ ](?<year>\d{2}|\d{4})$");
        if (monthFirst.Success)
        {
            var parsedMonth = int.Parse(monthFirst.Groups["month"].Value, CultureInfo.InvariantCulture);
            var yearText = monthFirst.Groups["year"].Value;
            var parsedYear = int.Parse(yearText, CultureInfo.InvariantCulture);
            if (yearText.Length == 2)
            {
                parsedYear += 2000;
            }

            return FormatExpiry(parsedYear, parsedMonth);
        }

        var compact = Regex.Match(value, @"^(?<month>\d{2})(?<year>\d{2}|\d{4})$");
        if (compact.Success)
        {
            var parsedMonth = int.Parse(compact.Groups["month"].Value, CultureInfo.InvariantCulture);
            var yearText = compact.Groups["year"].Value;
            var parsedYear = int.Parse(yearText, CultureInfo.InvariantCulture);
            if (yearText.Length == 2)
            {
                parsedYear += 2000;
            }

            return FormatExpiry(parsedYear, parsedMonth);
        }

        return null;
    }

    private static string? FormatExpiry(int year, int month)
    {
        if (month < 1 || month > 12 || year < 1900 || year > 9999)
        {
            return null;
        }

        return $"{year:D4}-{month:D2}";
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}
