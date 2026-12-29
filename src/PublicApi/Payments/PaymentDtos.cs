using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. "US". Required when a billing address is given.</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details. Held in memory for the duration of one request only: never stored, never logged.</summary>
public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>"YYYY-MM", "MM/YY" or "MM/YYYY".</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput(redacted)";
}

public sealed class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class ShipToInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class CreateOrderInput
{
    public List<OrderLineInput>? Items { get; set; }
    public ShipToInput? ShipTo { get; set; }
}

public sealed class PayInput
{
    /// <summary>Pay with one of the caller's saved cards ...</summary>
    public int? PaymentMethodId { get; set; }
    /// <summary>... or with a one-off card. Exactly one of the two.</summary>
    public CardInput? Card { get; set; }
}

public sealed class RefundInput
{
    /// <summary>Caller-supplied idempotency key (required). Same key = same refund.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of what remains refundable.</summary>
    public decimal? Amount { get; set; }
}

public sealed record RefundDto(int OrderId, string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public sealed record PaymentDto(
    string? PayPalOrderId,
    string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IReadOnlyList<RefundDto> Refunds, int? PaymentMethodId);

public sealed record OrderLineDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public sealed record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderLineDto> Items, PaymentDto? Payment);

public sealed record PaymentMethodDto(int PaymentMethodId, string Brand, string LastDigits, string Expiry, string Description, DateTimeOffset CreatedAt);
