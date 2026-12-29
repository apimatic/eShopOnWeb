using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineDto
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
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

public class BillingAddressDto
{
    public string? CountryCode { get; set; }
    public string? PostalCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
}

/// <summary>Card details as typed by the shopper. Never logged, never persisted.</summary>
public class CardDto
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CardDto(redacted)";
}

public class PayBody
{
    /// <summary>Card details for a one-off payment, or...</summary>
    public CardDto? Card { get; set; }
    /// <summary>...one of the caller's saved cards.</summary>
    public int? SavedPaymentMethodId { get; set; }
}

public class RefundBody
{
    /// <summary>Caller-supplied idempotency key; the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
}

public record RefundView(int Id, string CallerKey, decimal Amount, string Currency, string Status, string? PayPalRefundId, DateTimeOffset CreatedAt);

public record PaymentView(
    string Status, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? CardBrand, string? CardLastDigits, string? LastError, IReadOnlyList<RefundView> Refunds);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, string State, IReadOnlyList<OrderLineView> Items, PaymentView Payment);

public record SavedCardView(int PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName, string Description);
