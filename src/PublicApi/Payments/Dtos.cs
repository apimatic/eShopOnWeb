using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details as sent by the shopper. Held in memory for one request only; ToString never prints them.</summary>
public sealed class CardDetails
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are accepted too).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }

    public override string ToString() => "CardDetails { redacted }";

    /// <summary>Validates and normalizes; throws a 400 rule exception naming the field, never its value.</summary>
    public CardInput ToInput()
    {
        var number = Regex.Replace(Number ?? string.Empty, @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{12,19}$")) throw new PaymentRuleException(400, "card.number must be 12-19 digits.");
        if (!Regex.IsMatch(SecurityCode ?? string.Empty, @"^\d{3,4}$")) throw new PaymentRuleException(400, "card.securityCode must be 3 or 4 digits.");
        var expiry = NormalizeExpiry(Expiry);
        return new CardInput(number, expiry, SecurityCode!, string.IsNullOrWhiteSpace(Name) ? null : Name.Trim());
    }

    private static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        int year, month;
        var m = Regex.Match(s, @"^(\d{4})-(\d{2})$");
        if (m.Success) { year = int.Parse(m.Groups[1].Value); month = int.Parse(m.Groups[2].Value); }
        else if ((m = Regex.Match(s, @"^(\d{2})/(\d{2}|\d{4})$")).Success)
        {
            month = int.Parse(m.Groups[1].Value);
            year = int.Parse(m.Groups[2].Value);
            if (year < 100) year += 2000;
        }
        else throw new PaymentRuleException(400, "card.expiry must be YYYY-MM.");
        if (month is < 1 or > 12) throw new PaymentRuleException(400, "card.expiry has an invalid month.");
        var now = DateTime.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month)) throw new PaymentRuleException(400, "card.expiry is in the past.");
        return $"{year:D4}-{month:D2}";
    }
}

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public class PlaceOrderRequest
{
    public List<PlaceOrderItem>? Items { get; set; }
}
public class PayOrderRequest
{
    /// <summary>One-off card. Mutually exclusive with <see cref="PaymentMethodId"/>.</summary>
    public CardDetails? Card { get; set; }
    /// <summary>Id of one of the caller's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}
public class RefundOrderRequest
{
    /// <summary>Caller-supplied idempotency key: repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Amount to refund; omit for everything still refundable.</summary>
    public decimal? Amount { get; set; }
}
public class SavePaymentMethodRequest
{
    public CardDetails? Card { get; set; }
    /// <summary>Optional: repeating the same key returns the card saved the first time.</summary>
    public string? IdempotencyKey { get; set; }
}

public record PaymentMethodDto(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string? CardholderName, string Description, DateTimeOffset CreatedAt);
public record RefundDto(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentDto(string Status, string Currency, decimal Amount, string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? CardBrand, string? CardLast4, string? FailureReason, List<RefundDto> Refunds);
public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderDto(int OrderId, DateTimeOffset OrderDate, string Status, decimal Total, string Currency, List<OrderItemDto> Items, PaymentDto Payment);
