using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ParsedPlaceOrder
{
    public List<PlaceOrderItemInput> Items { get; set; } = new();
    public ShippingAddressInput? ShippingAddress { get; set; }
}

public class ParsedPayOrder
{
    public CardPaymentInput? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

public class ParsedRefund
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

public static class PaymentRequestParser
{
    public static async Task<JsonElement?> ReadJsonBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new System.IO.StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new PaymentOperationException(400, "Request body must be valid JSON.");
        }
    }

    public static string GetUserName(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(401, "The authenticated token does not contain a shopper identity.");
        }

        return name!;
    }

    public static ParsedPlaceOrder ParsePlaceOrder(JsonElement? body)
    {
        if (body is null)
        {
            throw new PaymentOperationException(400, "A request body with order items is required.");
        }

        var root = body.Value;
        var result = new ParsedPlaceOrder();
        JsonElement? itemsElement = null;

        if (root.ValueKind == JsonValueKind.Array)
        {
            itemsElement = root;
        }
        else if (TryGetProperty(root, out var itemsProp, "items", "catalogItems", "catalog_items", "orderItems", "order_items", "orderLines", "order_lines", "lines", "lineItems", "line_items"))
        {
            if (itemsProp.ValueKind == JsonValueKind.Array)
            {
                itemsElement = itemsProp;
            }
        }

        if (itemsElement.HasValue && itemsElement.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsElement.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var catalogItemId = GetInt(item, "catalogItemId", "catalog_item_id", "itemId", "item_id", "productId", "product_id", "id");
                var quantity = GetInt(item, "quantity", "qty", "units", "count") ?? 0;
                if (!catalogItemId.HasValue)
                {
                    throw new PaymentOperationException(400, "Each order item must include a catalogItemId.");
                }
                result.Items.Add(new PlaceOrderItemInput
                {
                    CatalogItemId = catalogItemId.Value,
                    Quantity = quantity
                });
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            var catalogItemId = GetInt(root, "catalogItemId", "catalog_item_id", "itemId", "item_id", "productId", "product_id");
            if (catalogItemId.HasValue)
            {
                result.Items.Add(new PlaceOrderItemInput
                {
                    CatalogItemId = catalogItemId.Value,
                    Quantity = GetInt(root, "quantity", "qty", "units", "count") ?? 0
                });
            }
        }

        if (root.ValueKind == JsonValueKind.Object
            && TryGetProperty(root, out var shipping, "shippingAddress", "shipping_address", "shipToAddress", "ship_to_address", "address", "shipping")
            && shipping.ValueKind == JsonValueKind.Object)
        {
            result.ShippingAddress = new ShippingAddressInput
            {
                Street = GetString(shipping, "street", "addressLine1", "address_line_1", "line1", "address1", "address"),
                City = GetString(shipping, "city", "adminArea2", "admin_area_2", "town"),
                State = GetString(shipping, "state", "adminArea1", "admin_area_1", "province", "region"),
                Country = GetString(shipping, "country", "countryCode", "country_code"),
                ZipCode = GetString(shipping, "zipCode", "zip_code", "zip", "postalCode", "postal_code", "postcode")
            };
        }

        return result;
    }

    public static ParsedPayOrder ParsePayOrder(JsonElement? body)
    {
        if (body is null)
        {
            throw new PaymentOperationException(400, "A request body with card details or paymentMethodId is required.");
        }

        var root = body.Value;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PaymentOperationException(400, "The pay request body must be a JSON object.");
        }

        var result = new ParsedPayOrder();
        var paymentMethodId = GetInt(root, "paymentMethodId", "payment_method_id", "savedCardId", "saved_card_id", "savedPaymentMethodId", "saved_payment_method_id");
        if (paymentMethodId.HasValue)
        {
            result.PaymentMethodId = paymentMethodId.Value;
        }

        JsonElement? cardElement = null;
        if (TryGetProperty(root, out var paymentSource, "paymentSource", "payment_source") && paymentSource.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(paymentSource, out var nestedCard, "card") && nestedCard.ValueKind == JsonValueKind.Object)
            {
                cardElement = nestedCard;
            }
        }

        if (!cardElement.HasValue && TryGetProperty(root, out var card, "card", "cardDetails", "card_details") && card.ValueKind == JsonValueKind.Object)
        {
            cardElement = card;
        }

        if (!cardElement.HasValue && (TryGetProperty(root, out _, "number", "cardNumber", "card_number", "pan")))
        {
            cardElement = root;
        }

        if (cardElement.HasValue)
        {
            result.Card = ParseCard(cardElement.Value);
        }

        return result;
    }

    public static CardPaymentInput ParseSaveCard(JsonElement? body)
    {
        if (body is null)
        {
            throw new PaymentOperationException(400, "A request body with card details is required.");
        }

        var root = body.Value;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PaymentOperationException(400, "The card request body must be a JSON object.");
        }

        if (TryGetProperty(root, out var paymentSource, "paymentSource", "payment_source") && paymentSource.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(paymentSource, out var nestedCard, "card") && nestedCard.ValueKind == JsonValueKind.Object)
            {
                return ParseCard(nestedCard);
            }
        }

        if (TryGetProperty(root, out var card, "card", "cardDetails", "card_details") && card.ValueKind == JsonValueKind.Object)
        {
            return ParseCard(card);
        }

        return ParseCard(root);
    }

    public static ParsedRefund ParseRefund(JsonElement? body, HttpRequest request)
    {
        var result = new ParsedRefund();
        if (body.HasValue && body.Value.ValueKind == JsonValueKind.Object)
        {
            result.Amount = GetDecimal(body.Value, "amount", "value", "refundAmount", "refund_amount");
            result.IdempotencyKey = GetString(body.Value, "idempotencyKey", "idempotency_key", "requestId", "request_id", "key");
            result.Reason = GetString(body.Value, "reason", "noteToPayer", "note_to_payer", "note");
        }

        if (string.IsNullOrWhiteSpace(result.IdempotencyKey))
        {
            var header = request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? request.Headers["X-Idempotency-Key"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(header))
            {
                result.IdempotencyKey = header;
            }
        }

        return result;
    }

    private static CardPaymentInput ParseCard(JsonElement card)
    {
        var name = GetString(card, "name", "cardholderName", "cardHolderName", "card_holder_name", "holderName", "holder_name") ?? string.Empty;
        var number = GetString(card, "number", "cardNumber", "card_number", "pan") ?? string.Empty;
        var expiry = GetString(card, "expiry", "expiryDate", "expiry_date", "expiration", "expirationDate", "expiration_date", "exp");
        if (string.IsNullOrWhiteSpace(expiry))
        {
            var month = GetInt(card, "expiryMonth", "expiry_month", "expMonth", "exp_month", "expirationMonth", "expiration_month", "month");
            var year = GetInt(card, "expiryYear", "expiry_year", "expYear", "exp_year", "expirationYear", "expiration_year", "year");
            if (month.HasValue && year.HasValue)
            {
                var normalizedYear = year.Value < 100 ? 2000 + year.Value : year.Value;
                expiry = $"{normalizedYear:0000}-{month.Value:00}";
            }
        }

        var securityCode = GetString(card, "securityCode", "security_code", "cvv", "cvc", "cvv2", "cardSecurityCode", "card_security_code") ?? string.Empty;
        var billing = new BillingAddressInput();

        if (TryGetProperty(card, out var billingElement, "billingAddress", "billing_address", "billing") && billingElement.ValueKind == JsonValueKind.Object)
        {
            billing.AddressLine1 = GetString(billingElement, "addressLine1", "address_line_1", "line1", "address1", "street", "address");
            billing.AddressLine2 = GetString(billingElement, "addressLine2", "address_line_2", "line2", "address2");
            billing.City = GetString(billingElement, "city", "adminArea2", "admin_area_2", "town");
            billing.State = GetString(billingElement, "state", "adminArea1", "admin_area_1", "province", "region");
            billing.PostalCode = GetString(billingElement, "postalCode", "postal_code", "zip", "zipCode", "zip_code", "postcode");
            billing.CountryCode = GetString(billingElement, "countryCode", "country_code", "country");
        }
        else
        {
            billing.AddressLine1 = "123 Main St";
            billing.City = "City";
            billing.State = "CA";
            billing.PostalCode = "00000";
            billing.CountryCode = GetString(card, "countryCode", "country_code", "country") ?? "US";
        }

        if (string.IsNullOrWhiteSpace(billing.CountryCode))
        {
            billing.CountryCode = "US";
        }

        return new CardPaymentInput
        {
            Name = name,
            Number = number,
            Expiry = expiry ?? string.Empty,
            SecurityCode = securityCode,
            BillingAddress = billing
        };
    }

    private static string NormalizeName(string name)
        => name.Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();

    public static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var normalizedProperty = NormalizeName(property.Name);
                foreach (var name in names)
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(normalizedProperty, NormalizeName(name), StringComparison.Ordinal))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }
        }

        value = default;
        return false;
    }

    public static string? GetString(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names) || value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    public static int? GetInt(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static decimal? GetDecimal(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
