using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class Fmt
{
    public static string Amount(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal? ParseAmount(Money? m) =>
        m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static decimal? ParseAmount(string? v) =>
        v is not null && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static Money Money(string currency, decimal amount) => new() { CurrencyCode = currency, Value = Amount(amount) };

    public static DateTimeOffset? Time(string? s) =>
        s is not null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    public static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    public static string Hmac(string key, string data) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    /// <summary>Unique per order, creation time and attempt: PayPal refuses a repeated invoice id, and ids restart when a database is reset.</summary>
    public static string InvoiceId(int orderId, DateTimeOffset orderDate, int attempt) => $"{InvoicePrefix}{orderId}-{orderDate.ToUnixTimeMilliseconds()}-{attempt}";
    public const string InvoicePrefix = "eshop-order-";

    /// <summary>Stable per order and distinct across database resets (order ids restart); keeps PayPal request ids from replaying an older order.</summary>
    public static string OrderTag(int orderId, DateTimeOffset orderDate) => $"{orderId}-{orderDate.ToUnixTimeMilliseconds()}";
}

// ---- requests ----
public record BillingAddressDto(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

public record CardDto(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressDto? BillingAddress)
{
    // Card details must never reach a log line or an exception message.
    public override string ToString() => "CardDto(redacted)";
}

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<PlaceOrderItem>? Items, ShipToDto? ShipTo);
public record ShipToDto(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayRequest(CardDto? Card, string? PaymentMethodId);
public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);

// ---- views ----
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string RefundId, string Status, decimal Amount, string Currency, DateTimeOffset CreatedAt);

public record PaymentView(
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    string? LastError);

public record OrderView(
    int OrderId,
    DateTimeOffset OrderDate,
    string Status,
    decimal Total,
    string Currency,
    List<OrderItemView> Items,
    PaymentView? Payment,
    List<RefundView> Refunds);

public record RefundResultView(string RefundId, int OrderId, string Status, decimal Amount, string Currency, string OrderStatus, decimal TotalRefunded, decimal RefundableRemaining);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName, string Description, DateTimeOffset CreatedAt);
