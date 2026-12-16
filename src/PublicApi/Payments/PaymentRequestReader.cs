using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentRequestReader
{
    public static async Task<JsonElement?> ReadBodyAsync(HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(httpContext.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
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
            throw new PaymentOperationException(400, "The request body is not valid JSON.");
        }
    }

    public static string GetUserName(HttpContext httpContext)
    {
        var user = httpContext.User;
        var value = user?.Identity?.Name
                    ?? user?.FindFirstValue(ClaimTypes.Name)
                    ?? user?.FindFirstValue("name")
                    ?? user?.FindFirstValue("unique_name")
                    ?? user?.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? user?.FindFirstValue("sub")
                    ?? user?.FindFirstValue("preferred_username");

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        return value;
    }

    public static bool IsAdministrator(HttpContext httpContext)
    {
        return httpContext.User?.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true;
    }

    public static IReadOnlyList<OrderItemRequest> ParseOrderItems(JsonElement? body)
    {
        if (body == null)
        {
            throw new PaymentOperationException(400, "A JSON request body with order items is required.");
        }

        JsonElement itemsElement;
        if (body.Value.ValueKind == JsonValueKind.Array)
        {
            itemsElement = body.Value;
        }
        else if (!TryGetProperty(body.Value, out itemsElement,
                     "items", "orderItems", "order_items", "lines", "catalogItems", "products") ||
                 itemsElement.ValueKind != JsonValueKind.Array)
        {
            throw new PaymentOperationException(400, "The request must contain an 'items' array of catalog item ids and quantities.");
        }

        var items = new List<OrderItemRequest>();
        foreach (var element in itemsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;

            var catalogItemId = GetInt(element,
                "catalogItemId", "catalog_item_id", "productId", "product_id", "itemId", "item_id", "id");
            var quantity = GetInt(element, "quantity", "qty", "units", "count") ?? 1;

            if (!catalogItemId.HasValue)
            {
                throw new PaymentOperationException(400, "Every order item must include a catalogItemId.");
            }

            items.Add(new OrderItemRequest
            {
                CatalogItemId = catalogItemId.Value,
                Quantity = quantity
            });
        }

        if (items.Count == 0)
        {
            throw new PaymentOperationException(400, "The order must contain at least one item.");
        }

        return items;
    }

    public static Address ParseShippingAddress(JsonElement? body)
    {
        JsonElement? addressElement = null;
        if (body.HasValue && body.Value.ValueKind == JsonValueKind.Object &&
            TryGetProperty(body.Value, out var candidate,
                "shippingAddress", "shipping_address", "shipToAddress", "ship_to_address", "address") &&
            candidate.ValueKind == JsonValueKind.Object)
        {
            addressElement = candidate;
        }

        if (addressElement == null)
        {
            return new Address("Unknown", "Unknown", "NA", "US", "00000");
        }

        var address = addressElement.Value;
        var street = GetString(address, "street", "street1", "addressLine1", "address_line_1", "line1", "address1");
        var city = GetString(address, "city", "adminArea2", "admin_area_2", "town");
        var state = GetString(address, "state", "adminArea1", "admin_area_1", "province", "region");
        var country = GetString(address, "country", "countryCode", "country_code") ?? "US";
        var zip = GetString(address, "zipCode", "zip_code", "zip", "postalCode", "postal_code", "postal");

        return new Address(
            string.IsNullOrWhiteSpace(street) ? "Unknown" : street!,
            string.IsNullOrWhiteSpace(city) ? "Unknown" : city!,
            string.IsNullOrWhiteSpace(state) ? "NA" : state!,
            string.IsNullOrWhiteSpace(country) ? "US" : country!,
            string.IsNullOrWhiteSpace(zip) ? "00000" : zip!);
    }

    public static int? ParseSavedPaymentMethodId(JsonElement? body)
    {
        if (body == null || body.Value.ValueKind != JsonValueKind.Object) return null;

        var direct = GetInt(body.Value,
            "paymentMethodId", "payment_method_id", "savedPaymentMethodId", "saved_payment_method_id",
            "savedCardId", "saved_card_id", "cardId", "card_id");
        if (direct.HasValue) return direct;

        if (TryGetProperty(body.Value, out var nested,
                "paymentMethod", "payment_method", "savedCard", "saved_card") &&
            nested.ValueKind == JsonValueKind.Object)
        {
            return GetInt(nested, "id", "paymentMethodId", "payment_method_id");
        }

        return null;
    }

    public static CardDetails? ParseCard(JsonElement? body, string? defaultName = null)
    {
        if (body == null) return null;

        JsonElement source;
        if (body.Value.ValueKind == JsonValueKind.Object &&
            TryGetProperty(body.Value, out var nested,
                "card", "cardDetails", "card_details", "paymentCard", "payment_card") &&
            nested.ValueKind == JsonValueKind.Object)
        {
            source = nested;
        }
        else if (body.Value.ValueKind == JsonValueKind.Object)
        {
            source = body.Value;
        }
        else
        {
            return null;
        }

        var number = GetString(source, "number", "cardNumber", "card_number", "pan");
        var expiry = GetString(source, "expiry", "expiration", "expirationDate", "expiration_date", "expiryDate", "expiry_date");
        var securityCode = GetString(source, "securityCode", "security_code", "cvv", "cvc", "cvn");
        var name = GetString(source, "name", "cardHolderName", "cardholderName", "card_holder_name", "holderName", "holder_name")
                   ?? defaultName;

        JsonElement? billingSource = null;
        if (TryGetProperty(source, out var billing,
                "billingAddress", "billing_address", "billing", "address") &&
            billing.ValueKind == JsonValueKind.Object)
        {
            billingSource = billing;
        }
        else if (body.Value.ValueKind == JsonValueKind.Object &&
                 TryGetProperty(body.Value, out var topBilling,
                     "billingAddress", "billing_address", "billing", "address") &&
                 topBilling.ValueKind == JsonValueKind.Object)
        {
            billingSource = topBilling;
        }

        if (string.IsNullOrWhiteSpace(number) &&
            string.IsNullOrWhiteSpace(expiry) &&
            string.IsNullOrWhiteSpace(securityCode) &&
            billingSource == null)
        {
            return null;
        }

        return new CardDetails
        {
            Number = number ?? string.Empty,
            Expiry = expiry ?? string.Empty,
            SecurityCode = securityCode ?? string.Empty,
            Name = name ?? string.Empty,
            BillingAddress = ParseBillingAddress(billingSource)
        };
    }

    public static CardBillingAddress? ParseBillingAddress(JsonElement? element)
    {
        if (element == null || element.Value.ValueKind != JsonValueKind.Object) return null;

        var address = element.Value;
        return new CardBillingAddress
        {
            AddressLine1 = GetString(address, "addressLine1", "address_line_1", "line1", "street", "street1", "address1"),
            AddressLine2 = GetString(address, "addressLine2", "address_line_2", "line2", "street2", "address2"),
            City = GetString(address, "city", "adminArea2", "admin_area_2", "town"),
            State = GetString(address, "state", "adminArea1", "admin_area_1", "province", "region"),
            PostalCode = GetString(address, "postalCode", "postal_code", "zipCode", "zip_code", "zip", "postal"),
            CountryCode = GetString(address, "countryCode", "country_code", "country")
        };
    }

    public static string? ParseRefundIdempotencyKey(HttpContext httpContext, JsonElement? body)
    {
        var fromBody = body.HasValue && body.Value.ValueKind == JsonValueKind.Object
            ? GetString(body.Value, "idempotencyKey", "idempotency_key", "idempotency-key", "key", "requestId", "request_id")
            : null;

        if (!string.IsNullOrWhiteSpace(fromBody)) return fromBody!.Trim();

        foreach (var header in new[] { "Idempotency-Key", "X-Idempotency-Key", "PayPal-Request-Id" })
        {
            var value = httpContext.Request.Headers[header].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value)) return value!.Trim();
        }

        return null;
    }

    public static decimal? ParseRefundAmount(JsonElement? body)
    {
        if (body == null || body.Value.ValueKind != JsonValueKind.Object) return null;
        return GetDecimal(body.Value, "amount", "refundAmount", "refund_amount", "value");
    }

    public static string? ParseRefundReason(JsonElement? body)
    {
        if (body == null || body.Value.ValueKind != JsonValueKind.Object) return null;
        return GetString(body.Value, "reason", "note", "noteToPayer", "note_to_payer", "description");
    }

    public static DateTimeOffset ParseIsoDateTime(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(400, $"Query parameter '{parameterName}' is required in ISO-8601 date-time format.");
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return parsed;
        }

        throw new PaymentOperationException(400, $"Query parameter '{parameterName}' must be an ISO-8601 date-time.");
    }

    private static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names)) return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static decimal? GetDecimal(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names)) return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
