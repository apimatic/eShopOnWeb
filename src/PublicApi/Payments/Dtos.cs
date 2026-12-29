using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderRequestBody
{
    public List<OrderLineRequest> Items { get; set; } = new();
    public ShipToAddressRequest? ShipToAddress { get; set; }
}

public class CardRequestBody
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    public override string ToString() => "CardRequestBody(redacted)";
}

public class PayOrderRequestBody
{
    /// <summary>Card details for a one-off payment...</summary>
    public CardRequestBody? Card { get; set; }
    /// <summary>...or one of the shopper's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}

public class RefundRequestBody
{
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied idempotency key (scoped to the order).</summary>
    public string? IdempotencyKey { get; set; }
}

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string RefundId, string Status, decimal Amount, DateTimeOffset CreatedAt, string IdempotencyKey);

public record PaymentView(
    string Status,
    string Currency,
    decimal Amount,
    string? CardBrand,
    string? CardLastDigits,
    bool PaidWithSavedCard,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    decimal? AuthorizedAmount,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    DateTimeOffset? CapturedAt,
    decimal RefundedAmount,
    decimal RefundableAmount,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(
    int OrderId,
    string BuyerId,
    DateTimeOffset OrderDate,
    decimal Total,
    string Currency,
    string Status,
    IReadOnlyList<OrderItemView> Items,
    PaymentView Payment);
