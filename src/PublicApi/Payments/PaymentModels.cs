using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineDto
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class AddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderRequest
{
    public List<OrderLineDto>? Items { get; set; }
    public AddressDto? ShipToAddress { get; set; }
}

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details. Held in memory for the duration of one call only; ToString never prints them.</summary>
public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are also accepted).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public override string ToString() => "[card details withheld]";
}

public class PayRequest
{
    public CardInput? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

public class RefundRequestDto
{
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of whatever is still refundable.</summary>
    public decimal? Amount { get; set; }
}

public class SavePaymentMethodRequest
{
    public CardInput? Card { get; set; }
    /// <summary>Optional: repeating a save under the same key never vaults the card twice.</summary>
    public string? IdempotencyKey { get; set; }
    public override string ToString() => "[payment method request withheld]";
}

public record PaymentMethodDto(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description);

public record RefundDto(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentDto(
    string Currency, decimal ExpectedAmount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, string? Card, IReadOnlyList<RefundDto> Refunds);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Quantity);

public record OrderDto(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency, IReadOnlyList<OrderLineView> Items, PaymentDto? Payment);
