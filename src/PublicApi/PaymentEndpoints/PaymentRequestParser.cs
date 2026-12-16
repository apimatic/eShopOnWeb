using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentRequestParser
{
    public static string RequireUserName(HttpContext httpContext)
    {
        var userName = httpContext.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.", "UNAUTHENTICATED");
        }
        return userName!;
    }

    public static async Task<JsonDocument?> ReadBodyAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (httpContext.Request.ContentLength == 0)
        {
            return null;
        }

        using var reader = new StreamReader(httpContext.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new PaymentOperationException(400, "Request body is not valid JSON.", "INVALID_JSON");
        }
    }

    public static List<OrderItemRequest> ParseOrderItems(JsonElement root)
    {
        var items = new List<OrderItemRequest>();
        var itemsElement = FindProperty(root, "items", "orderItems", "order_items", "lineItems");
        if (itemsElement.HasValue && itemsElement.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsElement.Value.EnumerateArray())
            {
                items.Add(ParseOrderItem(item));
            }
            return items;
        }

        if (FindProperty(root, "catalogItemId", "catalogItemID", "productId", "itemId") is not null)
        {
            items.Add(ParseOrderItem(root));
        }

        return items;
    }

    private static OrderItemRequest ParseOrderItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new PaymentOperationException(400, "Each order item must be a JSON object.", "INVALID_ORDER_ITEM");
        }

        var catalogItemId = GetInt(FindProperty(item, "catalogItemId", "catalogItemID", "productId", "itemId", "id", "catalogId"));
        var quantity = GetInt(FindProperty(item, "quantity", "units", "qty", "count"));
        if (!catalogItemId.HasValue || !quantity.HasValue)
        {
            throw new PaymentOperationException(400, "Each order item requires catalogItemId and quantity.", "INVALID_ORDER_ITEM");
        }

        return new OrderItemRequest
        {
            CatalogItemId = catalogItemId.Value,
            Quantity = quantity.Value
        };
    }

    public static ShippingAddressDetails? ParseShippingAddress(JsonElement root)
    {
        var address = FindProperty(root, "shippingAddress", "shipping_address", "shipToAddress", "ship_to_address", "address");
        if (!address.HasValue || address.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var element = address.Value;
        return new ShippingAddressDetails
        {
            Street = GetString(FindProperty(element, "street", "addressLine1", "address_line_1", "line1")),
            City = GetString(FindProperty(element, "city", "adminArea2", "admin_area_2")),
            State = GetString(FindProperty(element, "state", "adminArea1", "admin_area_1", "province")),
            Country = GetString(FindProperty(element, "country", "countryCode", "country_code")),
            ZipCode = GetString(FindProperty(element, "zipCode", "zip_code", "postalCode", "postal_code", "zip"))
        };
    }

    public static string? ParsePaymentMethodId(JsonElement root)
    {
        var element = FindProperty(root, "paymentMethodId", "payment_method_id", "savedPaymentMethodId", "saved_payment_method_id", "savedCardId", "saved_card_id", "cardId", "card_id", "paymentMethod", "payment_method");
        if (!element.HasValue)
        {
            return null;
        }
        if (element.Value.ValueKind == JsonValueKind.Object)
        {
            var nested = FindProperty(element.Value, "id", "paymentMethodId", "payment_method_id");
            return nested.HasValue ? GetString(nested.Value) : null;
        }
        return GetString(element.Value);
    }

    public static CardDetails? ParseCard(JsonElement root)
    {
        var cardElement = FindProperty(root, "card", "cardDetails", "card_details", "paymentCard", "payment_card");
        var hasNestedCard = cardElement.HasValue && cardElement.Value.ValueKind == JsonValueKind.Object;
        var source = hasNestedCard ? cardElement!.Value : root;

        var number = GetString(FindProperty(source, "number", "cardNumber", "card_number", "pan"));
        var expiry = GetString(FindProperty(source, "expiry", "expiryDate", "expiry_date", "expiration", "expirationDate", "expiration_date", "exp", "expires"));
        var securityCode = GetString(FindProperty(source, "securityCode", "security_code", "cvv", "cvc", "cvn", "cardSecurityCode"));
        var name = GetString(FindProperty(source, "name", "cardholderName", "cardholder_name", "holderName", "holder_name"));

        if (string.IsNullOrWhiteSpace(number)
            && string.IsNullOrWhiteSpace(expiry)
            && string.IsNullOrWhiteSpace(securityCode)
            && string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var billingElement = FindProperty(source, "billingAddress", "billing_address", "billing");
        if (!billingElement.HasValue && hasNestedCard)
        {
            billingElement = FindProperty(root, "billingAddress", "billing_address", "billing");
        }

        BillingAddressDetails? billing = null;
        if (billingElement.HasValue && billingElement.Value.ValueKind == JsonValueKind.Object)
        {
            var b = billingElement.Value;
            billing = new BillingAddressDetails
            {
                AddressLine1 = GetString(FindProperty(b, "addressLine1", "address_line_1", "line1", "street")),
                AddressLine2 = GetString(FindProperty(b, "addressLine2", "address_line_2", "line2")),
                AdminArea1 = GetString(FindProperty(b, "adminArea1", "admin_area_1", "state", "stateOrProvince")),
                AdminArea2 = GetString(FindProperty(b, "adminArea2", "admin_area_2", "city")),
                PostalCode = GetString(FindProperty(b, "postalCode", "postal_code", "zipCode", "zip_code", "zip")),
                CountryCode = GetString(FindProperty(b, "countryCode", "country_code", "country"))
            };
        }

        return new CardDetails
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billing
        };
    }

    public static PaymentRequest ParsePaymentRequest(JsonElement? root)
    {
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object)
        {
            return new PaymentRequest();
        }

        return new PaymentRequest
        {
            PaymentMethodId = ParsePaymentMethodId(root.Value),
            Card = ParseCard(root.Value)
        };
    }

    public static decimal? ParseRefundAmount(JsonElement? root)
    {
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var amount = FindProperty(root.Value, "amount", "refundAmount", "refund_amount");
        if (!amount.HasValue)
        {
            return null;
        }
        return GetDecimal(amount.Value);
    }

    public static string? ParseIdempotencyKey(HttpContext httpContext, JsonElement? root)
    {
        if (root.HasValue && root.Value.ValueKind == JsonValueKind.Object)
        {
            var bodyKey = GetString(FindProperty(root.Value, "idempotencyKey", "idempotency_key", "requestId", "request_id", "key"));
            if (!string.IsNullOrWhiteSpace(bodyKey))
            {
                return bodyKey;
            }
        }

        foreach (var headerName in new[] { "Idempotency-Key", "X-Idempotency-Key", "PayPal-Request-Id" })
        {
            var value = httpContext.Request.Headers[headerName].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    public static string? ParseRefundNote(JsonElement? root)
    {
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return GetString(FindProperty(root.Value, "note", "reason", "noteToPayer", "note_to_payer", "description", "refundReason"));
    }

    public static JsonElement? FindProperty(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var normalizedNames = names.Select(NormalizeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (normalizedNames.Contains(NormalizeName(property.Name)))
            {
                return property.Value;
            }
        }
        return null;
    }

    public static string? GetString(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    public static decimal? GetDecimal(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var nested = FindProperty(value, "value", "amount");
            if (nested.HasValue)
            {
                return GetDecimal(nested);
            }
        }
        return null;
    }

    public static int? GetInt(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string NormalizeName(string name)
    {
        return name.Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
    }
}

