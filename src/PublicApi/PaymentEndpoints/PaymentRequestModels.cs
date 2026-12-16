using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    public AddressRequest? ShippingAddress { get; set; }
    public AddressRequest? ShipToAddress { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public IReadOnlyList<OrderItemInput> ResolveItems()
    {
        if (Items is not null && Items.Count > 0)
        {
            var result = new List<OrderItemInput>();
            foreach (var item in Items)
            {
                if (item is null)
                {
                    continue;
                }

                var catalogItemId = item.ResolveCatalogItemId();
                var quantity = item.ResolveQuantity();
                if (catalogItemId.HasValue && quantity.HasValue)
                {
                    result.Add(new OrderItemInput(catalogItemId.Value, quantity.Value));
                }
            }

            return result;
        }

        var singleCatalogItemId = CatalogItemId
            ?? RequestValueReader.GetInt(Extra, "catalog_item_id", "itemId", "item_id");
        var singleQuantity = Quantity
            ?? RequestValueReader.GetInt(Extra, "qty", "units");

        if (singleCatalogItemId.HasValue && singleQuantity.HasValue)
        {
            return new[] { new OrderItemInput(singleCatalogItemId.Value, singleQuantity.Value) };
        }

        return Array.Empty<OrderItemInput>();
    }

    public ShippingAddressInput? ResolveShippingAddress()
    {
        var address = ShippingAddress
            ?? ShipToAddress
            ?? RequestValueReader.GetObject<AddressRequest>(Extra, "shipping_address", "ship_to_address", "shippingAddress", "shipToAddress");
        return address?.ToShippingAddressInput();
    }
}

public class CreateOrderItemRequest
{
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    public int? Qty { get; set; }
    public int? Units { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public int? ResolveCatalogItemId()
    {
        return CatalogItemId ?? RequestValueReader.GetInt(Extra, "catalog_item_id", "itemId", "item_id", "id");
    }

    public int? ResolveQuantity()
    {
        return Quantity ?? Qty ?? Units ?? RequestValueReader.GetInt(Extra, "qty", "units");
    }
}

public class AddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Zip { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public ShippingAddressInput ToShippingAddressInput()
    {
        return new ShippingAddressInput(
            RequestValueReader.GetString(Extra, "street", "address_line_1", "addressLine1") ?? Street ?? AddressLine1 ?? string.Empty,
            RequestValueReader.GetString(Extra, "city", "admin_area_2", "adminArea2") ?? City ?? AdminArea2 ?? string.Empty,
            RequestValueReader.GetString(Extra, "state", "admin_area_1", "adminArea1") ?? State ?? AdminArea1 ?? string.Empty,
            RequestValueReader.GetString(Extra, "country", "country_code", "countryCode") ?? Country ?? CountryCode ?? string.Empty,
            RequestValueReader.GetString(Extra, "zipCode", "zip_code", "postal_code", "postalCode") ?? ZipCode ?? Zip ?? PostalCode ?? string.Empty);
    }

    public PayPalBillingAddress ToBillingAddress()
    {
        return new PayPalBillingAddress(
            RequestValueReader.GetString(Extra, "address_line_1", "addressLine1") ?? AddressLine1 ?? Street ?? string.Empty,
            RequestValueReader.GetString(Extra, "address_line_2", "addressLine2") ?? AddressLine2,
            RequestValueReader.GetString(Extra, "admin_area_2", "adminArea2", "city") ?? AdminArea2 ?? City ?? string.Empty,
            RequestValueReader.GetString(Extra, "admin_area_1", "adminArea1", "state") ?? AdminArea1 ?? State ?? string.Empty,
            RequestValueReader.GetString(Extra, "postal_code", "postalCode", "zip_code", "zipCode") ?? PostalCode ?? ZipCode ?? Zip ?? string.Empty,
            RequestValueReader.GetString(Extra, "country_code", "countryCode", "country") ?? CountryCode ?? Country ?? string.Empty);
    }
}

public class CardDetailsRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Pan { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv2 { get; set; }
    public AddressRequest? BillingAddress { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public bool HasCardDetails()
    {
        return !string.IsNullOrWhiteSpace(ResolveNumber())
            || !string.IsNullOrWhiteSpace(ResolveExpiry())
            || !string.IsNullOrWhiteSpace(ResolveSecurityCode())
            || !string.IsNullOrWhiteSpace(ResolveName());
    }

    public PayPalCardDetails ToPayPalCardDetails()
    {
        var billingRequest = BillingAddress
            ?? RequestValueReader.GetObject<AddressRequest>(Extra, "billing_address", "billingAddress");
        var billing = billingRequest?.ToBillingAddress()
            ?? new PayPalBillingAddress(string.Empty, null, string.Empty, string.Empty, string.Empty, string.Empty);

        return new PayPalCardDetails(
            ResolveName() ?? string.Empty,
            ResolveNumber() ?? string.Empty,
            ResolveExpiry() ?? string.Empty,
            ResolveSecurityCode() ?? string.Empty,
            billing);
    }

    public string? ResolveName()
    {
        return RequestValueReader.GetString(Extra, "cardholder_name", "cardholderName")
            ?? Name
            ?? CardholderName;
    }

    public string? ResolveNumber()
    {
        return RequestValueReader.GetString(Extra, "card_number", "cardNumber")
            ?? Number
            ?? CardNumber
            ?? Pan;
    }

    public string? ResolveExpiry()
    {
        var explicitExpiry = RequestValueReader.GetString(Extra, "expiration_date", "expirationDate", "expiry_date", "expiryDate")
            ?? Expiry
            ?? Expiration
            ?? ExpirationDate;
        if (!string.IsNullOrWhiteSpace(explicitExpiry))
        {
            return explicitExpiry;
        }

        var month = RequestValueReader.GetInt(Extra, "expiry_month", "expiryMonth", "expiration_month", "expirationMonth");
        var year = RequestValueReader.GetInt(Extra, "expiry_year", "expiryYear", "expiration_year", "expirationYear");
        if (month.HasValue && year.HasValue && month.Value is >= 1 and <= 12)
        {
            var yearValue = year.Value < 100 ? 2000 + year.Value : year.Value;
            return $"{yearValue:D4}-{month.Value:D2}";
        }

        return null;
    }

    public string? ResolveSecurityCode()
    {
        return RequestValueReader.GetString(Extra, "security_code", "securityCode", "cvv2")
            ?? SecurityCode
            ?? Cvv
            ?? Cvc
            ?? Cvv2;
    }
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }
    public string? Alias { get; set; }

    public PayPalCardDetails ResolveCard()
    {
        if (Card is not null && Card.HasCardDetails())
        {
            return Card.ToPayPalCardDetails();
        }

        return ToPayPalCardDetails();
    }
}

public class PayOrderRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }

    public int? ResolvePaymentMethodId()
    {
        return PaymentMethodId
            ?? SavedCardId
            ?? RequestValueReader.GetInt(Extra, "payment_method_id", "saved_card_id", "savedCardId");
    }

    public PayPalCardDetails? ResolveCard()
    {
        if (Card is not null && Card.HasCardDetails())
        {
            return Card.ToPayPalCardDetails();
        }

        return HasCardDetails() ? ToPayPalCardDetails() : null;
    }
}

public class RefundRequest
{
    public JsonElement? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public decimal? ResolveAmount()
    {
        if (!Amount.HasValue || Amount.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var element = Amount.Value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var numberValue))
        {
            return numberValue;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("value", out var valueElement))
        {
            if (valueElement.ValueKind == JsonValueKind.Number && valueElement.TryGetDecimal(out var objectNumber))
            {
                return objectNumber;
            }

            if (valueElement.ValueKind == JsonValueKind.String
                && decimal.TryParse(valueElement.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var objectParsed))
            {
                return objectParsed;
            }
        }

        throw new PaymentException(400, "Refund amount is invalid.");
    }

    public string? ResolveIdempotencyKey(string? headerValue)
    {
        var bodyKey = IdempotencyKey
            ?? RequestValueReader.GetString(Extra, "idempotency_key");
        return !string.IsNullOrWhiteSpace(bodyKey) ? bodyKey : headerValue;
    }

    public string? ResolveReason()
    {
        return Reason
            ?? NoteToPayer
            ?? RequestValueReader.GetString(Extra, "note_to_payer");
    }
}

public class MyOrdersResponse
{
    public List<OrderDto> Orders { get; set; } = new();
}

public class PaymentMethodsResponse
{
    public List<SavedCardDto> PaymentMethods { get; set; } = new();
}

internal static class RequestValueReader
{
    public static string? GetString(Dictionary<string, JsonElement>? extra, params string[] names)
    {
        var value = GetElement(extra, names);
        if (!value.HasValue)
        {
            return null;
        }

        var element = value.Value;
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    public static int? GetInt(Dictionary<string, JsonElement>? extra, params string[] names)
    {
        var value = GetElement(extra, names);
        if (!value.HasValue)
        {
            return null;
        }

        var element = value.Value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static T? GetObject<T>(Dictionary<string, JsonElement>? extra, params string[] names) where T : class
    {
        var value = GetElement(extra, names);
        if (!value.HasValue || value.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(
                value.Value.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonElement? GetElement(Dictionary<string, JsonElement>? extra, params string[] names)
    {
        if (extra is null)
        {
            return null;
        }

        foreach (var name in names)
        {
            foreach (var pair in extra)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return null;
    }
}
