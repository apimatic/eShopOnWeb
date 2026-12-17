using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentApiHelpers
{
    public static string GetCallerIdentity(ClaimsPrincipal user)
    {
        var identity = user.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(identity))
        {
            return identity;
        }

        identity = user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub")
            ?? user.FindFirstValue("unique_name")
            ?? user.FindFirstValue("name");

        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new ApiException(401, "The caller identity could not be determined from the token.", "IDENTITY_MISSING");
        }

        return identity;
    }

    public static async Task<JsonElement?> ReadJsonBodyAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        using var reader = new System.IO.StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ApiException(400, "The request body is not valid JSON.", "INVALID_JSON");
        }
    }

    public static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (element.TryGetProperty(name, out value))
                {
                    return true;
                }
            }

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
        }

        value = default;
        return false;
    }

    public static string? GetString(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names))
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

        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        if (value.ValueKind == JsonValueKind.Object &&
            TryGetProperty(value, out var amountValue, "value") &&
            amountValue.ValueKind == JsonValueKind.String &&
            decimal.TryParse(amountValue.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var nestedParsed))
        {
            return nestedParsed;
        }

        return null;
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

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static List<OrderItemInput> ParseOrderItems(JsonElement root)
    {
        JsonElement itemsElement = default;
        var found = false;

        if (root.ValueKind == JsonValueKind.Array)
        {
            itemsElement = root;
            found = true;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 TryGetProperty(root, out var items, "items", "orderItems", "order_items", "lines"))
        {
            itemsElement = items;
            found = true;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 TryGetProperty(root, out _, "catalogItemId", "catalog_item_id", "productId", "product_id"))
        {
            itemsElement = JsonSerializer.SerializeToElement(new[] { root });
            found = true;
        }

        if (!found || itemsElement.ValueKind != JsonValueKind.Array)
        {
            throw new ApiException(400, "The request must include an 'items' array of catalog items and quantities.", "ORDER_ITEMS_REQUIRED");
        }

        var result = new List<OrderItemInput>();
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ApiException(400, "Each order item must be an object.", "INVALID_ORDER_ITEM");
            }

            var catalogItemId = GetInt(item, "catalogItemId", "catalog_item_id", "productId", "product_id", "itemId", "item_id", "id");
            var quantity = GetInt(item, "quantity", "qty", "count", "units");
            if (!catalogItemId.HasValue || !quantity.HasValue)
            {
                throw new ApiException(400, "Each order item must include catalogItemId and quantity.", "INVALID_ORDER_ITEM");
            }

            result.Add(new OrderItemInput { CatalogItemId = catalogItemId.Value, Quantity = quantity.Value });
        }

        return result;
    }

    public static ShippingAddressInput? ParseShippingAddress(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(root, out var address, "shippingAddress", "shipping_address", "shipToAddress", "ship_to_address", "shipping"))
        {
            return null;
        }

        if (address.ValueKind == JsonValueKind.Object &&
            TryGetProperty(address, out var nested, "address") &&
            nested.ValueKind == JsonValueKind.Object)
        {
            address = nested;
        }

        if (address.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new ShippingAddressInput
        {
            Street = GetString(address, "street", "addressLine1", "address_line_1", "line1"),
            City = GetString(address, "city", "admin_area_2", "adminArea2"),
            State = GetString(address, "state", "admin_area_1", "adminArea1", "province", "region"),
            Country = GetString(address, "country", "countryCode", "country_code"),
            ZipCode = GetString(address, "zipCode", "zip_code", "postalCode", "postal_code", "zip")
        };
    }

    public static BillingAddressInput? ParseBillingAddress(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(element, out var address, "billingAddress", "billing_address", "address"))
        {
            return null;
        }

        if (address.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new BillingAddressInput
        {
            AddressLine1 = GetString(address, "addressLine1", "address_line_1", "line1", "street"),
            AddressLine2 = GetString(address, "addressLine2", "address_line_2", "line2"),
            City = GetString(address, "city", "admin_area_2", "adminArea2"),
            State = GetString(address, "state", "admin_area_1", "adminArea1", "province", "region"),
            CountryCode = GetString(address, "countryCode", "country_code", "country"),
            PostalCode = GetString(address, "postalCode", "postal_code", "zipCode", "zip_code", "zip")
        };
    }

    public static CardDetailsInput? ParseCard(JsonElement? root)
    {
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var element = root.Value;
        if (TryGetProperty(element, out var cardElement, "card") && cardElement.ValueKind == JsonValueKind.Object)
        {
            element = cardElement;
        }

        var number = GetString(element, "number", "cardNumber", "card_number", "pan");
        var expiry = GetString(element, "expiry", "expiration", "expiryDate", "expiry_date", "expirationDate", "expiration_date", "expDate", "exp_date");
        if (string.IsNullOrWhiteSpace(expiry))
        {
            var month = GetString(element, "expMonth", "exp_month", "month", "expiryMonth", "expiry_month");
            var year = GetString(element, "expYear", "exp_year", "year", "expiryYear", "expiry_year");
            if (!string.IsNullOrWhiteSpace(month) && !string.IsNullOrWhiteSpace(year))
            {
                var monthNumber = int.TryParse(month, out var parsedMonth) ? parsedMonth : 0;
                var yearNumber = int.TryParse(year, out var parsedYear) ? parsedYear : 0;
                if (yearNumber < 100)
                {
                    yearNumber += 2000;
                }
                if (monthNumber >= 1 && monthNumber <= 12 && yearNumber > 0)
                {
                    expiry = $"{yearNumber:D4}-{monthNumber:D2}";
                }
            }
        }

        var securityCode = GetString(element, "securityCode", "security_code", "cvv", "cvc", "cardCvv", "card_cvv", "cvv2");
        var name = GetString(element, "name", "cardholderName", "cardholder_name", "cardHolderName", "holderName", "holder_name");
        var billingAddress = ParseBillingAddress(element);

        if (string.IsNullOrWhiteSpace(number) &&
            string.IsNullOrWhiteSpace(expiry) &&
            string.IsNullOrWhiteSpace(securityCode) &&
            string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new CardDetailsInput
        {
            Number = number ?? string.Empty,
            Expiry = expiry ?? string.Empty,
            SecurityCode = securityCode ?? string.Empty,
            Name = name ?? string.Empty,
            BillingAddress = billingAddress
        };
    }

    public static int? ParsePaymentMethodId(JsonElement? root)
    {
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var element = root.Value;
        var direct = GetInt(element, "paymentMethodId", "payment_method_id", "savedPaymentMethodId", "saved_payment_method_id", "savedCardId", "saved_card_id");
        if (direct.HasValue)
        {
            return direct;
        }

        if (TryGetProperty(element, out var nested, "paymentMethod", "payment_method", "savedCard", "saved_card") &&
            nested.ValueKind == JsonValueKind.Object)
        {
            return GetInt(nested, "id", "paymentMethodId", "payment_method_id");
        }

        return null;
    }

    public static (decimal? Amount, string IdempotencyKey) ParseRefundRequest(JsonElement? body, HttpRequest request, string? queryKey = null)
    {
        decimal? amount = null;
        string? key = null;

        if (body.HasValue && body.Value.ValueKind == JsonValueKind.Object)
        {
            amount = GetDecimal(body.Value, "amount", "refundAmount", "refund_amount");
            key = GetString(body.Value, "idempotencyKey", "idempotency_key", "idempotency-key", "requestId", "request_id", "key");
        }

        key ??= request.Headers["Idempotency-Key"].FirstOrDefault()
            ?? request.Headers["X-Idempotency-Key"].FirstOrDefault()
            ?? request.Headers["PayPal-Request-Id"].FirstOrDefault()
            ?? request.Query["idempotencyKey"].FirstOrDefault()
            ?? request.Query["idempotency_key"].FirstOrDefault()
            ?? queryKey;

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ApiException(400, "An idempotency key is required (body 'idempotencyKey' or 'Idempotency-Key' header).", "IDEMPOTENCY_KEY_REQUIRED");
        }

        return (amount, key.Trim());
    }

    public static Dictionary<string, object?> ToRefundResponse(RefundInfo refund)
    {
        return new Dictionary<string, object?>
        {
            ["refundId"] = refund.RefundId,
            ["id"] = refund.RefundId,
            ["orderId"] = refund.OrderId,
            ["paypalRefundId"] = refund.PayPalRefundId,
            ["amount"] = refund.Amount,
            ["currency"] = refund.Currency,
            ["status"] = refund.Status,
            ["idempotencyKey"] = refund.IdempotencyKey,
            ["paypalFee"] = refund.PaypalFee,
            ["fee"] = refund.PaypalFee,
            ["netAmount"] = refund.NetAmount,
            ["createdAt"] = refund.CreatedAt
        };
    }

    public static Dictionary<string, object?> ToOrderResponse(OrderResult order)
    {
        var refunds = order.Refunds.Select(ToRefundResponse).ToList();
        var items = order.Items.Select(i => new Dictionary<string, object?>
        {
            ["catalogItemId"] = i.CatalogItemId,
            ["productName"] = i.ProductName,
            ["unitPrice"] = i.UnitPrice,
            ["quantity"] = i.Quantity
        }).ToList();

        var payment = new Dictionary<string, object?>
        {
            ["paypalOrderId"] = order.PayPalOrderId,
            ["authorizationId"] = order.AuthorizationId,
            ["authorizationStatus"] = order.AuthorizationStatus,
            ["authorizationExpiresAt"] = order.AuthorizationExpiresAt,
            ["captureId"] = order.CaptureId,
            ["captureStatus"] = order.CaptureStatus,
            ["capturedAmount"] = order.CapturedAmount,
            ["paypalFee"] = order.PaypalFee,
            ["fee"] = order.PaypalFee,
            ["netAmount"] = order.NetAmount,
            ["net"] = order.NetAmount,
            ["refundedAmount"] = order.RefundedAmount,
            ["savedPaymentMethodId"] = order.SavedPaymentMethodId,
            ["refunds"] = refunds
        };

        return new Dictionary<string, object?>
        {
            ["orderId"] = order.OrderId,
            ["id"] = order.OrderId,
            ["status"] = order.Status,
            ["paymentStatus"] = order.PaymentStatus,
            ["paymentState"] = order.PaymentStatus,
            ["total"] = order.Total,
            ["totalAmount"] = order.Total,
            ["currency"] = order.Currency,
            ["orderDate"] = order.OrderDate,
            ["fulfilledAt"] = order.FulfilledAt,
            ["cancelledAt"] = order.CancelledAt,
            ["items"] = items,
            ["payment"] = payment,
            ["paypalOrderId"] = order.PayPalOrderId,
            ["authorizationId"] = order.AuthorizationId,
            ["authorizationStatus"] = order.AuthorizationStatus,
            ["authorizationExpiresAt"] = order.AuthorizationExpiresAt,
            ["captureId"] = order.CaptureId,
            ["captureStatus"] = order.CaptureStatus,
            ["capturedAmount"] = order.CapturedAmount,
            ["paypalFee"] = order.PaypalFee,
            ["fee"] = order.PaypalFee,
            ["netAmount"] = order.NetAmount,
            ["net"] = order.NetAmount,
            ["refundedAmount"] = order.RefundedAmount,
            ["savedPaymentMethodId"] = order.SavedPaymentMethodId,
            ["refunds"] = refunds
        };
    }

    public static Dictionary<string, object?> ToPaymentMethodResponse(SavedPaymentMethodInfo method)
    {
        return new Dictionary<string, object?>
        {
            ["paymentMethodId"] = method.PaymentMethodId,
            ["id"] = method.PaymentMethodId,
            ["brand"] = method.Brand,
            ["last4"] = method.Last4,
            ["lastDigits"] = method.Last4,
            ["expiry"] = method.Expiry,
            ["cardholderName"] = method.CardholderName,
            ["name"] = method.CardholderName,
            ["createdAt"] = method.CreatedAt
        };
    }

    public static Dictionary<string, object?> ToRefundResultResponse(OrderRefundResult result)
    {
        return new Dictionary<string, object?>
        {
            ["refundId"] = result.RefundId,
            ["id"] = result.RefundId,
            ["orderId"] = result.OrderId,
            ["paypalRefundId"] = result.PayPalRefundId,
            ["amount"] = result.Amount,
            ["currency"] = result.Currency,
            ["status"] = result.Status,
            ["idempotencyKey"] = result.IdempotencyKey,
            ["totalRefunded"] = result.TotalRefunded,
            ["refundedAmount"] = result.TotalRefunded,
            ["capturedAmount"] = result.CapturedAmount,
            ["remainingRefundable"] = result.RemainingRefundable
        };
    }

    public static Dictionary<string, object?> ToTransactionResponse(PayPalTransactionInfo transaction)
    {
        return new Dictionary<string, object?>
        {
            ["transactionId"] = transaction.TransactionId,
            ["paypalReferenceId"] = transaction.PayPalReferenceId,
            ["referenceIdType"] = transaction.ReferenceIdType,
            ["eventCode"] = transaction.EventCode,
            ["status"] = transaction.Status,
            ["transactionStatus"] = transaction.Status,
            ["amount"] = transaction.Amount,
            ["transactionAmount"] = transaction.Amount,
            ["currency"] = transaction.Currency,
            ["fee"] = transaction.Fee,
            ["feeCurrency"] = transaction.FeeCurrency,
            ["invoiceId"] = transaction.InvoiceId,
            ["customId"] = transaction.CustomId,
            ["transactionDate"] = transaction.TransactionDate,
            ["instrumentType"] = transaction.InstrumentType,
            ["instrumentSubType"] = transaction.InstrumentSubType
        };
    }
}
