using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.PublicApi.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Models;

public class BillingAddressRequest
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

    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }

    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
}

public class CardInputFields : BaseRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public string? ExpiryMonth { get; set; }
    public string? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? HolderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get; set; }

    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get; set; }

    [JsonPropertyName("cardholder_name")]
    public string? CardholderNameSnake { get; set; }

    [JsonPropertyName("expiry_month")]
    public string? ExpiryMonthSnake { get; set; }

    [JsonPropertyName("expiry_year")]
    public string? ExpiryYearSnake { get; set; }

    [JsonPropertyName("billing_address")]
    public BillingAddressRequest? BillingAddressSnake { get; set; }
}

public class PayOrderRequest : CardInputFields
{
    public CardInputFields? Card { get; set; }
    public CardInputFields? CardDetails { get; set; }

    [JsonPropertyName("card_details")]
    public CardInputFields? CardDetailsSnake { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? PaymentMethodId { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? SavedCardId { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? PaymentMethod { get; set; }

    [JsonPropertyName("payment_method_id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? PaymentMethodIdSnake { get; set; }

    [JsonPropertyName("saved_card_id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? SavedCardIdSnake { get; set; }
}

public class SavePaymentMethodRequest : CardInputFields
{
    public CardInputFields? Card { get; set; }
    public CardInputFields? CardDetails { get; set; }

    [JsonPropertyName("card_details")]
    public CardInputFields? CardDetailsSnake { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public JsonElement? Amount { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? IdempotencyKey { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Key { get; set; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? RequestId { get; set; }

    public string? NoteToPayer { get; set; }

    [JsonPropertyName("idempotency_key")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? IdempotencyKeySnake { get; set; }

    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayerSnake { get; set; }
}

public class ResolvedBillingAddress
{
    public string AddressLine1 { get; init; } = string.Empty;
    public string? AddressLine2 { get; init; }
    public string City { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public string PostalCode { get; init; } = string.Empty;
    public string CountryCode { get; init; } = "US";
}

public class ResolvedCard
{
    public string Name { get; init; } = string.Empty;
    public string Number { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public ResolvedBillingAddress BillingAddress { get; init; } = new();
}

public static class CardInputResolver
{
    public static ResolvedCard Resolve(CardInputFields request, CardInputFields? nestedCard)
    {
        string? Pick(Func<CardInputFields, string?> selector)
        {
            return FirstNonEmpty(nestedCard is null ? null : selector(nestedCard), selector(request));
        }

        var number = NormalizeCardNumber(FirstNonEmpty(
            Pick(x => x.CardNumber),
            Pick(x => x.CardNumberSnake),
            Pick(x => x.Number)));
        if (string.IsNullOrWhiteSpace(number) || number.Length < 13 || number.Length > 19 || !AllDigits(number))
        {
            throw Exceptions.ApiException.BadRequest("A valid card number (13-19 digits) is required.");
        }

        var rawExpiry = FirstNonEmpty(
            Pick(x => x.Expiry),
            Pick(x => x.Expiration),
            Pick(x => x.ExpiryDate));
        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            var month = FirstNonEmpty(Pick(x => x.ExpiryMonth), Pick(x => x.ExpiryMonthSnake));
            var year = FirstNonEmpty(Pick(x => x.ExpiryYear), Pick(x => x.ExpiryYearSnake));
            if (!string.IsNullOrWhiteSpace(month) && !string.IsNullOrWhiteSpace(year))
            {
                rawExpiry = $"{year}-{month}";
            }
        }

        var expiry = NormalizeExpiry(rawExpiry);
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw Exceptions.ApiException.BadRequest("Card expiry is required (for example 2030-12).");
        }

        var securityCode = FirstNonEmpty(
            Pick(x => x.SecurityCode),
            Pick(x => x.SecurityCodeSnake),
            Pick(x => x.Cvv),
            Pick(x => x.Cvc));
        if (string.IsNullOrWhiteSpace(securityCode) || securityCode.Length is < 3 or > 4 || !AllDigits(securityCode))
        {
            throw Exceptions.ApiException.BadRequest("A valid card security code (3 or 4 digits) is required.");
        }

        var name = FirstNonEmpty(
            Pick(x => x.CardholderName),
            Pick(x => x.CardholderNameSnake),
            Pick(x => x.HolderName),
            Pick(x => x.Name));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "eShop Shopper";
        }

        var billing = nestedCard?.BillingAddress
                      ?? nestedCard?.BillingAddressSnake
                      ?? request.BillingAddress
                      ?? request.BillingAddressSnake;
        var resolvedBilling = ResolveBillingAddress(billing);

        return new ResolvedCard
        {
            Name = name!.Trim(),
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = resolvedBilling
        };
    }

    private static ResolvedBillingAddress ResolveBillingAddress(BillingAddressRequest? billing)
    {
        if (billing is null)
        {
            return new ResolvedBillingAddress
            {
                AddressLine1 = "123 Main St",
                City = "Seattle",
                State = "WA",
                PostalCode = "98101",
                CountryCode = "US"
            };
        }

        return new ResolvedBillingAddress
        {
            AddressLine1 = FirstNonEmpty(billing.AddressLine1, billing.AddressLine1Snake, billing.Street) ?? "123 Main St",
            AddressLine2 = FirstNonEmpty(billing.AddressLine2, billing.AddressLine2Snake),
            City = FirstNonEmpty(billing.City, billing.AdminArea2, billing.AdminArea2Snake) ?? "Seattle",
            State = FirstNonEmpty(billing.State, billing.AdminArea1, billing.AdminArea1Snake) ?? "WA",
            PostalCode = FirstNonEmpty(billing.PostalCode, billing.PostalCodeSnake, billing.ZipCode, billing.Zip) ?? "98101",
            CountryCode = (FirstNonEmpty(billing.CountryCode, billing.CountryCodeSnake, billing.Country) ?? "US").ToUpperInvariant()
        };
    }

    private static string? NormalizeCardNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var digits = new string(Array.FindAll(value.ToCharArray(), char.IsDigit));
        return digits;
    }

    private static string? NormalizeExpiry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 7 && trimmed[4] == '-' && AllDigits(trimmed[..4]) && AllDigits(trimmed[5..]))
        {
            return trimmed;
        }

        var parts = trimmed.Split(new[] { '/', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && AllDigits(parts[0]) && AllDigits(parts[1]))
        {
            string year;
            string month;
            if (parts[0].Length == 4)
            {
                year = parts[0];
                month = parts[1].PadLeft(2, '0');
            }
            else
            {
                month = parts[0].PadLeft(2, '0');
                year = parts[1].Length == 2 ? "20" + parts[1] : parts[1];
            }

            return $"{year}-{month}";
        }

        return trimmed;
    }

    private static string? FirstNonEmpty(params string?[] values)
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

    private static bool AllDigits(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
