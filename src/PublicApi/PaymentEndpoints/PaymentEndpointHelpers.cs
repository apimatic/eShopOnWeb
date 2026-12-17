using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointHelpers
{
    public static string? GetUserName(ClaimsPrincipal user)
    {
        if (user == null)
        {
            return null;
        }

        return user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst("name")?.Value;
    }

    public static IReadOnlyCollection<OrderItemInput> GetOrderItems(CreateOrderRequest request)
    {
        var source = request.Items
            ?? request.BasketItems
            ?? request.OrderItems
            ?? request.CatalogItems
            ?? request.Lines
            ?? new List<OrderItemRequest>();

        var result = new List<OrderItemInput>();
        foreach (var item in source)
        {
            if (item == null)
            {
                continue;
            }

            var catalogItemId = item.CatalogItemId != 0
                ? item.CatalogItemId
                : item.ItemId ?? item.ProductId ?? item.Id ?? 0;
            var quantity = item.Quantity != 0
                ? item.Quantity
                : item.Units ?? item.Qty ?? 0;
            result.Add(new OrderItemInput(catalogItemId, quantity));
        }

        if (result.Count == 0 &&
            request.CatalogItemIds != null &&
            request.CatalogItemIds.Count > 0)
        {
            var quantities = request.Quantities ?? new List<int>();
            for (var i = 0; i < request.CatalogItemIds.Count; i++)
            {
                var quantity = i < quantities.Count ? quantities[i] : 1;
                result.Add(new OrderItemInput(request.CatalogItemIds[i], quantity));
            }
        }

        if (result.Count == 0 && request.CatalogItemId.HasValue && request.CatalogItemId.Value > 0)
        {
            result.Add(new OrderItemInput(
                request.CatalogItemId.Value,
                request.Quantity ?? 1));
        }

        return result;
    }

    public static Address GetShippingAddress(CreateOrderRequest request)
    {
        var address = request.ShippingAddress ?? request.ShipToAddress ?? request.Address;
        var street = request.Street ?? request.ShippingStreet
            ?? address?.Street ?? address?.AddressLine1 ?? address?.AddressLine1Snake ?? "123 Main St.";
        var city = request.City ?? request.ShippingCity ?? address?.City ?? address?.CitySnake ?? "Kent";
        var state = request.State ?? request.ShippingState ?? address?.State ?? address?.StateSnake ?? "OH";
        var country = request.Country ?? request.ShippingCountry
            ?? address?.Country ?? address?.CountryCode ?? address?.CountryCodeSnake ?? "United States";
        var zip = request.ZipCode ?? request.Zip ?? request.PostalCode
            ?? request.ShippingZipCode ?? request.ShippingPostalCode
            ?? address?.ZipCode ?? address?.Zip ?? address?.PostalCode ?? address?.PostalCodeSnake ?? "44240";
        return new Address(street, city, state, country, zip);
    }

    public static CardInput GetCardInput(PayOrderRequest request)
    {
        var nested = request.Card ?? request.CardDetails ?? request.PaymentCard;
        return BuildCardInput(
            nested?.Number ?? nested?.CardNumber ?? nested?.CardNumberSnake
                ?? request.Number ?? request.CardNumber ?? request.CardNumberSnake,
            nested?.Expiry ?? nested?.ExpiryDate ?? nested?.ExpiryDateSnake ?? nested?.Expiration
                ?? request.Expiry ?? request.ExpiryDate ?? request.ExpiryDateSnake ?? request.Expiration,
            nested?.ExpiryMonth ?? request.ExpiryMonth,
            nested?.ExpiryYear ?? request.ExpiryYear,
            nested?.Cvv ?? nested?.Cvc ?? nested?.SecurityCode ?? nested?.SecurityCodeSnake
                ?? request.Cvv ?? request.Cvc ?? request.SecurityCode ?? request.SecurityCodeSnake,
            nested?.Name ?? nested?.CardholderName ?? nested?.CardholderNameSnake
                ?? request.Name ?? request.CardholderName ?? request.CardholderNameSnake,
            nested?.BillingAddress ?? nested?.BillingAddressSnake ?? nested?.Address
                ?? request.BillingAddress ?? request.BillingAddressSnake ?? request.Address);
    }

    public static CardInput GetCardInput(SavePaymentMethodRequest request)
    {
        var nested = request.Card ?? request.CardDetails ?? request.PaymentCard;
        return BuildCardInput(
            nested?.Number ?? nested?.CardNumber ?? nested?.CardNumberSnake
                ?? request.Number ?? request.CardNumber ?? request.CardNumberSnake,
            nested?.Expiry ?? nested?.ExpiryDate ?? nested?.ExpiryDateSnake ?? nested?.Expiration
                ?? request.Expiry ?? request.ExpiryDate ?? request.ExpiryDateSnake ?? request.Expiration,
            nested?.ExpiryMonth ?? request.ExpiryMonth,
            nested?.ExpiryYear ?? request.ExpiryYear,
            nested?.Cvv ?? nested?.Cvc ?? nested?.SecurityCode ?? nested?.SecurityCodeSnake
                ?? request.Cvv ?? request.Cvc ?? request.SecurityCode ?? request.SecurityCodeSnake,
            nested?.Name ?? nested?.CardholderName ?? nested?.CardholderNameSnake
                ?? request.Name ?? request.CardholderName ?? request.CardholderNameSnake,
            nested?.BillingAddress ?? nested?.BillingAddressSnake ?? nested?.Address
                ?? request.BillingAddress ?? request.BillingAddressSnake ?? request.Address);
    }

    public static string? GetSavedPaymentMethodId(PayOrderRequest request)
    {
        var candidate = JsonElementToString(request.PaymentMethodId)
            ?? JsonElementToString(request.SavedPaymentMethodId)
            ?? JsonElementToString(request.SavedCardId)
            ?? JsonElementToString(request.CardId);
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
    }

    public static decimal? GetRefundAmount(RefundOrderRequest? request)
    {
        if (request == null)
        {
            return null;
        }

        return ParseDecimal(request.Amount ?? request.RefundAmount, "amount");
    }

    public static string? GetRefundIdempotencyKey(RefundOrderRequest? request, HttpRequest httpRequest)
    {
        var key = request?.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            key = request?.Key;
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            key = httpRequest.Headers["Idempotency-Key"].FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            key = httpRequest.Headers["X-Idempotency-Key"].FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            key = httpRequest.Headers["PayPal-Request-Id"].FirstOrDefault();
        }

        return string.IsNullOrWhiteSpace(key) ? null : key!.Trim();
    }

    public static (DateTimeOffset From, DateTimeOffset To) ParseDateRange(string? from, string? to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new PaymentOperationException(
                400,
                "Query parameters 'from' and 'to' are required ISO-8601 date-times.");
        }

        if (!TryParseIsoDateTime(from!, out var fromDate) ||
            !TryParseIsoDateTime(to!, out var toDate))
        {
            throw new PaymentOperationException(
                400,
                "Query parameters 'from' and 'to' must be valid ISO-8601 date-times.");
        }

        return (fromDate, toDate);
    }

    public static Dictionary<string, object?> BuildOrderResponse(Order order, string? fallbackCurrency)
    {
        var payment = order.Payment;
        var currency = payment?.Currency ?? fallbackCurrency ?? string.Empty;
        var response = new Dictionary<string, object?>
        {
            ["orderId"] = order.Id,
            ["id"] = order.Id,
            ["buyerId"] = order.BuyerId,
            ["orderDate"] = order.OrderDate,
            ["status"] = order.Status.ToString(),
            ["orderStatus"] = order.Status.ToString(),
            ["fulfilmentStatus"] = order.Status.ToString(),
            ["total"] = order.Total(),
            ["currency"] = currency,
            ["fulfilledAt"] = order.FulfilledAt,
            ["cancelledAt"] = order.CancelledAt,
            ["paymentStatus"] = payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
            ["shipToAddress"] = new Dictionary<string, object?>
            {
                ["street"] = order.ShipToAddress?.Street,
                ["city"] = order.ShipToAddress?.City,
                ["state"] = order.ShipToAddress?.State,
                ["country"] = order.ShipToAddress?.Country,
                ["zipCode"] = order.ShipToAddress?.ZipCode
            },
            ["items"] = order.OrderItems.Select(item => new Dictionary<string, object?>
            {
                ["catalogItemId"] = item.ItemOrdered?.CatalogItemId,
                ["productName"] = item.ItemOrdered?.ProductName,
                ["unitPrice"] = item.UnitPrice,
                ["units"] = item.Units,
                ["quantity"] = item.Units,
                ["lineTotal"] = item.UnitPrice * item.Units
            }).ToList(),
            ["payment"] = payment == null ? null : BuildPaymentResponse(payment)
        };

        if (payment != null)
        {
            response["paypalOrderId"] = payment.PayPalOrderId;
            response["authorizationId"] = payment.AuthorizationId;
            response["authorizationStatus"] = payment.AuthorizationStatus;
            response["authorizationExpiresAt"] = payment.AuthorizationExpiresAt;
            response["authorizedAmount"] = payment.AuthorizedAmount;
            response["captureId"] = payment.CaptureId;
            response["captureStatus"] = payment.CaptureStatus;
            response["capturedAmount"] = payment.CapturedAmount;
            response["paypalFee"] = payment.PayPalFee;
            response["fee"] = payment.PayPalFee;
            response["netAmount"] = payment.NetAmount;
            response["netProceeds"] = payment.NetAmount;
            response["refundedAmount"] = payment.RefundedAmount;
            response["remainingRefundable"] = payment.RemainingRefundableAmount();
        }

        return response;
    }

    public static Dictionary<string, object?> BuildPaymentResponse(Payment payment)
    {
        return new Dictionary<string, object?>
        {
            ["id"] = payment.Id,
            ["paymentId"] = payment.Id,
            ["orderId"] = payment.OrderId,
            ["status"] = payment.Status.ToString(),
            ["paymentStatus"] = payment.Status.ToString(),
            ["currency"] = payment.Currency,
            ["amount"] = payment.Amount,
            ["authorizedAmount"] = payment.AuthorizedAmount,
            ["paypalOrderId"] = payment.PayPalOrderId,
            ["authorizationId"] = payment.AuthorizationId,
            ["authorizationStatus"] = payment.AuthorizationStatus,
            ["authorizationExpiresAt"] = payment.AuthorizationExpiresAt,
            ["captureId"] = payment.CaptureId,
            ["captureStatus"] = payment.CaptureStatus,
            ["capturedAmount"] = payment.CapturedAmount,
            ["paypalFee"] = payment.PayPalFee,
            ["fee"] = payment.PayPalFee,
            ["netAmount"] = payment.NetAmount,
            ["netProceeds"] = payment.NetAmount,
            ["refundedAmount"] = payment.RefundedAmount,
            ["remainingRefundable"] = payment.RemainingRefundableAmount(),
            ["savedPaymentMethodId"] = payment.SavedPaymentMethodId,
            ["createdAt"] = payment.CreatedAt,
            ["updatedAt"] = payment.UpdatedAt,
            ["refunds"] = payment.Refunds
                .OrderBy(refund => refund.Id)
                .Select(refund => BuildRefundResponse(refund, payment))
                .ToList()
        };
    }

    public static Dictionary<string, object?> BuildRefundResponse(Refund refund, Payment? payment)
    {
        var refundId = !string.IsNullOrWhiteSpace(refund.PayPalRefundId)
            ? refund.PayPalRefundId!
            : refund.Id.ToString(CultureInfo.InvariantCulture);
        return new Dictionary<string, object?>
        {
            ["refundId"] = refundId,
            ["paypalRefundId"] = refund.PayPalRefundId,
            ["id"] = refund.Id,
            ["amount"] = refund.Amount,
            ["currency"] = refund.Currency,
            ["status"] = refund.Status,
            ["idempotencyKey"] = refund.IdempotencyKey,
            ["reason"] = refund.Reason,
            ["createdAt"] = refund.CreatedAt,
            ["totalRefunded"] = payment?.RefundedAmount,
            ["remainingRefundable"] = payment?.RemainingRefundableAmount()
        };
    }

    public static Dictionary<string, object?> BuildPaymentMethodResponse(SavedPaymentMethod method)
    {
        return new Dictionary<string, object?>
        {
            ["paymentMethodId"] = method.Id,
            ["id"] = method.Id,
            ["brand"] = method.Brand,
            ["last4"] = method.Last4,
            ["lastDigits"] = method.Last4,
            ["expiry"] = method.Expiry,
            ["expiration"] = method.Expiry,
            ["cardholderName"] = method.CardholderName,
            ["name"] = method.CardholderName,
            ["createdAt"] = method.CreatedAt
        };
    }

    public static Dictionary<string, object?> BuildReconciliationResponse(
        ReconciliationReport report,
        string? fallbackCurrency)
    {
        var transactions = report.PayPalTransactions.Select(BuildTransactionResponse).ToList();
        var matched = report.Matched.Select(match => new Dictionary<string, object?>
        {
            ["transactionId"] = match.TransactionId,
            ["paypalReferenceId"] = match.PayPalReferenceId,
            ["transactionEventCode"] = match.TransactionEventCode,
            ["orderId"] = match.OrderId,
            ["matchReason"] = match.MatchReason
        }).ToList();
        var unmatchedPayPal = report.UnmatchedPayPalTransactions.Select(BuildTransactionResponse).ToList();
        var orders = report.Orders
            .Select(order => BuildOrderResponse(order, fallbackCurrency))
            .ToList();
        var unmatchedOrders = report.UnmatchedOrders
            .Select(order => BuildOrderResponse(order, fallbackCurrency))
            .ToList();

        return new Dictionary<string, object?>
        {
            ["from"] = report.From,
            ["to"] = report.To,
            ["paypalTransactions"] = transactions,
            ["paypalTransactionCount"] = transactions.Count,
            ["orders"] = orders,
            ["orderCount"] = orders.Count,
            ["matched"] = matched,
            ["unmatchedPayPalTransactions"] = unmatchedPayPal,
            ["unmatchedOrders"] = unmatchedOrders,
            ["paypalOnly"] = unmatchedPayPal,
            ["eshopOnly"] = unmatchedOrders
        };
    }

    private static Dictionary<string, object?> BuildTransactionResponse(PayPalTransactionRecord transaction)
    {
        return new Dictionary<string, object?>
        {
            ["transactionId"] = transaction.TransactionId,
            ["paypalReferenceId"] = transaction.PayPalReferenceId,
            ["paypalReferenceIdType"] = transaction.PayPalReferenceIdType,
            ["transactionEventCode"] = transaction.TransactionEventCode,
            ["transactionStatus"] = transaction.TransactionStatus,
            ["status"] = transaction.TransactionStatus,
            ["transactionInitiationDate"] = transaction.TransactionInitiationDate,
            ["amount"] = transaction.Amount,
            ["currency"] = transaction.Currency,
            ["feeAmount"] = transaction.FeeAmount,
            ["invoiceId"] = transaction.InvoiceId,
            ["customField"] = transaction.CustomField,
            ["subject"] = transaction.Subject,
            ["payerEmail"] = transaction.PayerEmail,
            ["instrumentType"] = transaction.InstrumentType,
            ["instrumentSubType"] = transaction.InstrumentSubType
        };
    }

    private static CardInput BuildCardInput(
        string? number,
        string? expiry,
        int? expiryMonth,
        int? expiryYear,
        string? securityCode,
        string? cardholderName,
        ShippingAddressRequest? billingAddress)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            throw new PaymentOperationException(
                400,
                "Card number is required, or provide a paymentMethodId for a saved card.");
        }

        var normalizedNumber = Regex.Replace(number!, @"[\s-]", string.Empty);
        if (!Regex.IsMatch(normalizedNumber, @"^[0-9]{13,19}$"))
        {
            throw new PaymentOperationException(400, "Card number is invalid.");
        }

        var normalizedExpiry = NormalizeExpiry(expiry, expiryMonth, expiryYear);
        var normalizedSecurityCode = string.IsNullOrWhiteSpace(securityCode)
            ? null
            : securityCode!.Trim();
        if (normalizedSecurityCode != null && !Regex.IsMatch(normalizedSecurityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentOperationException(400, "Card security code is invalid.");
        }

        var name = string.IsNullOrWhiteSpace(cardholderName) ? "eShop Shopper" : cardholderName!.Trim();
        return new CardInput(
            normalizedNumber,
            normalizedExpiry,
            normalizedSecurityCode,
            name,
            GetBillingAddress(billingAddress));
    }

    private static BillingAddressInput GetBillingAddress(ShippingAddressRequest? address)
    {
        return new BillingAddressInput(
            address?.AddressLine1 ?? address?.AddressLine1Snake ?? address?.Street,
            address?.AddressLine2 ?? address?.AddressLine2Snake,
            address?.City ?? address?.CitySnake,
            address?.State ?? address?.StateSnake,
            address?.PostalCode ?? address?.PostalCodeSnake ?? address?.ZipCode ?? address?.Zip,
            NormalizeCountryCode(address?.CountryCode ?? address?.CountryCodeSnake ?? address?.Country));
    }

    private static string? NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return null;
        }

        var trimmed = country.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "usa" or "us" => "US",
            "canada" => "CA",
            "united kingdom" or "uk" => "GB",
            "australia" => "AU",
            _ => trimmed.Length > 2 ? trimmed[..2].ToUpperInvariant() : trimmed.ToUpperInvariant()
        };
    }

    private static string NormalizeExpiry(string? expiry, int? expiryMonth, int? expiryYear)
    {
        int month;
        int year;

        if (expiryMonth.HasValue && expiryYear.HasValue)
        {
            month = expiryMonth.Value;
            year = expiryYear.Value < 100 ? 2000 + expiryYear.Value : expiryYear.Value;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(expiry))
            {
                throw new PaymentOperationException(
                    400,
                    "Card expiry is required in YYYY-MM format (for example 2028-12).");
            }

            var cleaned = expiry!.Trim().Replace('/', '-').Replace('.', '-');
            var parts = cleaned.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0].Length == 4)
            {
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out year) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out month))
                {
                    throw new PaymentOperationException(400, "Card expiry is invalid.");
                }
            }
            else if (parts.Length == 2 && parts[0].Length <= 2)
            {
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out month) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out year))
                {
                    throw new PaymentOperationException(400, "Card expiry is invalid.");
                }
                if (year < 100)
                {
                    year += 2000;
                }
            }
            else if (cleaned.Length == 6 && cleaned.All(char.IsDigit))
            {
                if (!int.TryParse(cleaned[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out year) ||
                    !int.TryParse(cleaned[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out month))
                {
                    throw new PaymentOperationException(400, "Card expiry is invalid.");
                }
            }
            else
            {
                throw new PaymentOperationException(
                    400,
                    "Card expiry must be in YYYY-MM format (for example 2028-12).");
            }
        }

        if (month < 1 || month > 12 || year < 2000 || year > 2099)
        {
            throw new PaymentOperationException(400, "Card expiry is invalid.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static string? JsonElementToString(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Number:
                return value.GetRawText();
            case JsonValueKind.Object:
                foreach (var propertyName in new[] { "id", "value", "paymentMethodId", "savedPaymentMethodId" })
                {
                    if (value.TryGetProperty(propertyName, out var nested))
                    {
                        var nestedValue = JsonElementToString(nested);
                        if (!string.IsNullOrWhiteSpace(nestedValue))
                        {
                            return nestedValue;
                        }
                    }
                }
                return null;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return null;
        }
    }

    private static decimal? ParseDecimal(JsonElement? element, string fieldName)
    {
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
                return value.GetDecimal();
            case JsonValueKind.String:
                if (decimal.TryParse(
                    value.GetString(),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var parsed))
                {
                    return parsed;
                }
                throw new PaymentOperationException(400, $"Refund {fieldName} is invalid.");
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (string.Equals(property.Name, "value", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property.Name, "amount", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParseDecimal(property.Value, fieldName);
                    }
                }
                throw new PaymentOperationException(400, $"Refund {fieldName} is invalid.");
            default:
                throw new PaymentOperationException(400, $"Refund {fieldName} is invalid.");
        }
    }

    private static bool TryParseIsoDateTime(string value, out DateTimeOffset result)
    {
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, styles, out result))
        {
            return true;
        }

        // An unencoded '+' in a query string is decoded as a space.
        return DateTimeOffset.TryParse(
            value.Replace(' ', '+'),
            CultureInfo.InvariantCulture,
            styles,
            out result);
    }
}
