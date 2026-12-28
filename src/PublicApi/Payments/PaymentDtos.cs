using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. "US".</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Card details are held in memory for the duration of one request only; never persisted or logged.</summary>
public class CardDto
{
    public string? Number { get; set; }
    /// <summary>"YYYY-MM".</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "Card(redacted)";
}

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

public class PlaceOrderRequest : BaseRequest
{
    public List<OrderLineDto> Items { get; set; } = new();
    public ShipToDto? ShipToAddress { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public CardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Required. Repeating a request under the same key never refunds twice.</summary>
    [Required] public string? IdempotencyKey { get; set; }
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardDto? Card { get; set; }
}

public record RefundView(string? RefundId, string? Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentView(
    string State, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? CardBrand, string? CardLast4, IReadOnlyList<RefundView> Refunds);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderItemView> Items, PaymentView Payment);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, DateTimeOffset CreatedAt);
