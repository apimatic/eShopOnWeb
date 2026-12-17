using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class CallerIdentity
{
    public static string GetBuyerId(ClaimsPrincipal? user)
    {
        var value = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(value))
        {
            value = user?.FindFirst(ClaimTypes.Name)?.Value;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            value = user?.FindFirst("name")?.Value
                ?? user?.FindFirst("unique_name")?.Value
                ?? user?.FindFirst("preferred_username")?.Value
                ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentException(401, "BUYER_REQUIRED", "An authenticated shopper is required.");
        }

        return value;
    }
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    public IReadOnlyList<CreateOrderItemModel> ResolveItems()
    {
        var source = Items ?? OrderItems ?? new List<CreateOrderItemRequest>();
        return source.Select(item => new CreateOrderItemModel
        {
            CatalogItemId = item.CatalogItemId != 0 ? item.CatalogItemId : item.Id ?? 0,
            Quantity = item.Quantity != 0 ? item.Quantity : item.Units ?? 0
        }).ToList();
    }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }

    public Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address ToAddress()
    {
        return new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(
            FirstNonEmpty(Street, AddressLine1) ?? "Not provided",
            FirstNonEmpty(City) ?? "Not provided",
            FirstNonEmpty(State) ?? string.Empty,
            FirstNonEmpty(Country, CountryCode) ?? "US",
            FirstNonEmpty(ZipCode, PostalCode) ?? "00000");
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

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
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public CardBillingAddressModel ToModel()
    {
        return new CardBillingAddressModel
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, Street),
            AddressLine2 = FirstNonEmpty(AddressLine2),
            City = FirstNonEmpty(City, AdminArea2),
            State = FirstNonEmpty(State, AdminArea1),
            PostalCode = FirstNonEmpty(PostalCode, ZipCode),
            CountryCode = FirstNonEmpty(CountryCode, Country)
        };
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public class CardDetailsRequest
{
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public CardDetailsRequest? Card { get; set; }
    public PaymentSourceRequest? PaymentSource { get; set; }

    public CardDetailsModel ResolveCard()
    {
        var source = Card ?? PaymentSource?.Card ?? this;
        var billing = source.BillingAddress ?? BillingAddress;
        return new CardDetailsModel
        {
            Number = FirstNonEmpty(source.CardNumber, source.Number, CardNumber, Number) ?? string.Empty,
            Expiry = FirstNonEmpty(source.Expiry, source.ExpiryDate, Expiry, ExpiryDate) ?? string.Empty,
            SecurityCode = FirstNonEmpty(source.SecurityCode, source.Cvv, source.Cvc, SecurityCode, Cvv, Cvc),
            CardholderName = FirstNonEmpty(source.CardholderName, source.Name, CardholderName, Name),
            BillingAddress = billing?.ToModel()
        };
    }

    protected static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public class PaymentSourceRequest
{
    public CardDetailsRequest? Card { get; set; }
}

public class PayOrderRequest : CardDetailsRequest
{
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public int? SavedPaymentMethodId { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    public int? ResolvePaymentMethodId() => PaymentMethodId ?? SavedCardId ?? SavedPaymentMethodId;
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
    public string? Alias { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class FulfilOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public JsonElement? Amount { get; set; }
    public JsonElement? RefundAmount { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    [JsonIgnore]
    public string? HeaderIdempotencyKey { get; set; }

    public string ResolveIdempotencyKey() =>
        FirstNonEmpty(IdempotencyKey, Key, HeaderIdempotencyKey) ?? string.Empty;

    public decimal? ResolveAmount()
    {
        var raw = Amount ?? RefundAmount;
        if (raw == null || raw.Value.ValueKind == JsonValueKind.Null || raw.Value.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        var element = raw.Value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("value", out var valueElement))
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
        }

        throw new PaymentException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be a number.");
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public class GetMyOrdersRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public int PaymentMethodId { get; set; }

    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}
