using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

// ------------------------------------------------------------------ requests

public class BillingAddressDto
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

/// <summary>Card details as typed by the shopper. Passed through to PayPal, never stored or logged.</summary>
public class CardDto
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    /// <summary>YYYY-MM (also accepted: MM/YYYY, MM/YY).</summary>
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? NameOnCard { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CardDto { ... }";

    public CardInput ToInput()
    {
        var number = Number ?? CardNumber;
        if (string.IsNullOrWhiteSpace(number))
            throw PaymentException.Invalid("Card number is required.");
        var expiry = NormalizeExpiry();
        var b = BillingAddress;
        return new CardInput(number, expiry, SecurityCode ?? Cvv, Name ?? NameOnCard,
            b?.CountryCode ?? b?.Country, b?.Street ?? b?.AddressLine1, b?.City, b?.State, b?.PostalCode ?? b?.ZipCode);
    }

    private string NormalizeExpiry()
    {
        if (ExpiryMonth is { } m && ExpiryYear is { } y)
            return string.Create(CultureInfo.InvariantCulture, $"{(y < 100 ? 2000 + y : y):D4}-{m:D2}");
        var e = (Expiry ?? string.Empty).Trim();
        if (Regex.IsMatch(e, @"^\d{4}-\d{2}$")) return e;
        var match = Regex.Match(e, @"^(\d{1,2})\s*/\s*(\d{2}|\d{4})$");
        if (match.Success)
        {
            var year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (year < 100) year += 2000;
            return string.Create(CultureInfo.InvariantCulture, $"{year:D4}-{int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture):D2}");
        }
        throw PaymentException.Invalid("Card expiry must be formatted YYYY-MM.");
    }
}

public class OrderLineDto
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class ShipToDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderBody
{
    public List<OrderLineDto>? Items { get; set; }
    public ShipToDto? ShipToAddress { get; set; }
}

public class PayOrderBody
{
    public CardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

public class RefundBody
{
    /// <summary>Leave empty to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class SaveCardBody : CardDto
{
}

// ------------------------------------------------------------------ responses

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundDto(string? RefundId, decimal Amount, string Status, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentDto(
    string Currency, decimal Amount, string? PaymentMethodId, string? CardBrand, string? CardLast4,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt,
    decimal RefundedAmount, decimal RefundableAmount, IReadOnlyList<RefundDto> Refunds);

public record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemDto> Items, PaymentDto? Payment);

public record RefundResponse(string? RefundId, int OrderId, decimal Amount, string Status, string OrderStatus, decimal RefundedAmount, decimal RefundableAmount);

public record SavedCardDto(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record SavedCardListDto(IReadOnlyList<SavedCardDto> PaymentMethods);

public record MyOrdersDto(IReadOnlyList<OrderDto> Orders);

public static class PaymentMapper
{
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "The caller could not be identified.");

    public static OrderDto ToDto(Order order, string fallbackCurrency)
    {
        var p = order.Payment;
        PaymentDto? payment = p == null ? null : new PaymentDto(
            p.Currency, p.Amount, p.PaymentMethodId, p.CardBrand, p.CardLast4,
            p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt,
            p.RefundedAmount(), p.CapturedAmount == null ? 0m : p.RefundableAmount(),
            p.Refunds.Select(r => new RefundDto(r.PayPalRefundId, r.Amount, r.Status, r.IdempotencyKey, r.CreatedAt)).ToList());
        return new OrderDto(order.Id, order.Status.ToString(), order.Total(), p?.Currency ?? fallbackCurrency, order.OrderDate,
            order.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            payment);
    }

    public static SavedCardDto ToDto(SavedCard c)
    {
        var brand = c.Brand ?? "Card";
        return new SavedCardDto(c.PaymentMethodId, c.Brand, c.Last4, c.Expiry,
            $"{brand} ending {c.Last4}" + (c.Expiry != null ? $" (expires {c.Expiry})" : string.Empty), c.CreatedAt);
    }
}
