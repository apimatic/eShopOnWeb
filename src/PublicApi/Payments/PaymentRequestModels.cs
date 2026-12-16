using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CardBillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }
    public string? AddressLine2 { get; set; }
    public string? Line2 { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }
    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
    public string? Country { get; set; }

    public BillingAddress ToBillingAddress()
    {
        return new BillingAddress
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, Line1, AddressLine1Snake) ?? string.Empty,
            AddressLine2 = FirstNonEmpty(AddressLine2, Line2, AddressLine2Snake),
            City = FirstNonEmpty(City, AdminArea2, AdminArea2Snake) ?? string.Empty,
            State = FirstNonEmpty(State, AdminArea1, AdminArea1Snake) ?? string.Empty,
            PostalCode = FirstNonEmpty(PostalCode, PostalCodeSnake, ZipCode, Zip) ?? string.Empty,
            CountryCode = FirstNonEmpty(CountryCode, CountryCodeSnake, Country) ?? "US"
        };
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
}

public class CardInput
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    [JsonPropertyName("cardholder_name")]
    public string? CardholderNameSnake { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get; set; }
    public string? Pan { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpMonth { get; set; }
    [JsonPropertyName("exp_month")]
    public int? ExpMonthSnake { get; set; }
    public int? ExpYear { get; set; }
    [JsonPropertyName("exp_year")]
    public int? ExpYearSnake { get; set; }
    public int? ExpiryMonth { get; set; }
    [JsonPropertyName("expiry_month")]
    public int? ExpiryMonthSnake { get; set; }
    public int? ExpiryYear { get; set; }
    [JsonPropertyName("expiry_year")]
    public int? ExpiryYearSnake { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get; set; }
    public CardBillingAddressInput? BillingAddress { get; set; }
    [JsonPropertyName("billing_address")]
    public CardBillingAddressInput? BillingAddressSnake { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public CardDetails ToCardDetails()
    {
        var expiry = FirstNonEmpty(Expiry, Expiration);
        if (string.IsNullOrWhiteSpace(expiry))
        {
            var month = ExpMonth ?? ExpMonthSnake ?? ExpiryMonth ?? ExpiryMonthSnake;
            var year = ExpYear ?? ExpYearSnake ?? ExpiryYear ?? ExpiryYearSnake;
            if (month.HasValue && year.HasValue)
            {
                var normalizedYear = year.Value < 100 ? year.Value + 2000 : year.Value;
                expiry = $"{normalizedYear:0000}-{month.Value:00}";
            }
        }

        BillingAddress billingAddress;
        var nestedAddress = BillingAddress ?? BillingAddressSnake;
        if (nestedAddress != null)
        {
            billingAddress = nestedAddress.ToBillingAddress();
        }
        else
        {
            billingAddress = new BillingAddress
            {
                AddressLine1 = FirstNonEmpty(AddressLine1, Line1) ?? string.Empty,
                AddressLine2 = FirstNonEmpty(AddressLine2),
                City = FirstNonEmpty(City) ?? string.Empty,
                State = FirstNonEmpty(State) ?? string.Empty,
                PostalCode = FirstNonEmpty(PostalCode, ZipCode, Zip) ?? string.Empty,
                CountryCode = FirstNonEmpty(CountryCode, Country) ?? "US"
            };
        }

        return new CardDetails
        {
            CardholderName = FirstNonEmpty(CardholderName, CardholderNameSnake, Name) ?? string.Empty,
            CardNumber = FirstNonEmpty(CardNumber, CardNumberSnake, Number, Pan) ?? string.Empty,
            Expiry = expiry ?? string.Empty,
            SecurityCode = FirstNonEmpty(SecurityCode, SecurityCodeSnake, Cvc, Cvv) ?? string.Empty,
            BillingAddress = billingAddress
        };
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
}

public class PaymentSourceInput
{
    public CardInput? Card { get; set; }
}

public class SavePaymentMethodRequest : CardInput
{
    public CardInput? Card { get; set; }
    public PaymentSourceInput? PaymentSource { get; set; }
    [JsonPropertyName("payment_source")]
    public PaymentSourceInput? PaymentSourceSnake { get; set; }

    public CardDetails ResolveCard()
    {
        if (Card != null)
        {
            return Card.ToCardDetails();
        }
        var source = PaymentSource ?? PaymentSourceSnake;
        if (source?.Card != null)
        {
            return source.Card.ToCardDetails();
        }
        return ToCardDetails();
    }
}

public class PayOrderRequest : CardInput
{
    public int OrderId { get; set; }
    public int? PaymentMethodId { get; set; }
    [JsonPropertyName("payment_method_id")]
    public int? PaymentMethodIdSnake { get; set; }
    public int? SavedCardId { get; set; }
    [JsonPropertyName("saved_card_id")]
    public int? SavedCardIdSnake { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    [JsonPropertyName("saved_payment_method_id")]
    public int? SavedPaymentMethodIdSnake { get; set; }
    public CardInput? Card { get; set; }
    public PaymentSourceInput? PaymentSource { get; set; }
    [JsonPropertyName("payment_source")]
    public PaymentSourceInput? PaymentSourceSnake { get; set; }

    public int? ResolvePaymentMethodId()
    {
        return PaymentMethodId ?? PaymentMethodIdSnake ?? SavedPaymentMethodId ?? SavedPaymentMethodIdSnake ?? SavedCardId ?? SavedCardIdSnake;
    }

    public CardDetails? ResolveCard()
    {
        if (Card != null)
        {
            return Card.ToCardDetails();
        }
        var source = PaymentSource ?? PaymentSourceSnake;
        if (source?.Card != null)
        {
            return source.Card.ToCardDetails();
        }

        if (!string.IsNullOrWhiteSpace(Number) || !string.IsNullOrWhiteSpace(CardNumber) || !string.IsNullOrWhiteSpace(CardNumberSnake)
            || !string.IsNullOrWhiteSpace(Pan)
            || !string.IsNullOrWhiteSpace(Expiry) || !string.IsNullOrWhiteSpace(Expiration)
            || ExpMonth.HasValue || ExpMonthSnake.HasValue || ExpYear.HasValue || ExpYearSnake.HasValue
            || ExpiryMonth.HasValue || ExpiryMonthSnake.HasValue || ExpiryYear.HasValue || ExpiryYearSnake.HasValue
            || !string.IsNullOrWhiteSpace(Cvc) || !string.IsNullOrWhiteSpace(Cvv) || !string.IsNullOrWhiteSpace(SecurityCode) || !string.IsNullOrWhiteSpace(SecurityCodeSnake))
        {
            return ToCardDetails();
        }

        return null;
    }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public JsonElement? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonPropertyName("idempotency_key")]
    public string? IdempotencyKeySnake { get; set; }
    public string? Note { get; set; }
    public string? NoteToPayer { get; set; }
    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayerSnake { get; set; }

    public decimal? ResolveAmount()
    {
        if (!Amount.HasValue)
        {
            return null;
        }

        var element = Amount.Value;
        switch (element.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Number:
                if (element.TryGetDecimal(out var number))
                {
                    return number;
                }
                break;
            case JsonValueKind.String:
                var text = element.GetString();
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
                break;
            case JsonValueKind.Object:
                if (element.TryGetProperty("value", out var valueElement))
                {
                    if (valueElement.ValueKind == JsonValueKind.Number && valueElement.TryGetDecimal(out var objNumber))
                    {
                        return objNumber;
                    }
                    if (valueElement.ValueKind == JsonValueKind.String
                        && decimal.TryParse(valueElement.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var objParsed))
                    {
                        return objParsed;
                    }
                }
                break;
        }

        throw new BusinessRuleException("Refund amount must be a valid decimal number.");
    }

    public string? ResolveNote()
    {
        return !string.IsNullOrWhiteSpace(Note) ? Note : (!string.IsNullOrWhiteSpace(NoteToPayer) ? NoteToPayer : NoteToPayerSnake);
    }
}
