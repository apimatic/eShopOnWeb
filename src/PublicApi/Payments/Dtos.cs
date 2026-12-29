using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PlaceOrderBody(List<PlaceOrderItem>? Items, ShipToInput? ShipTo);

public class PayBody
{
    /// <summary>One-off card details (never stored). Mutually exclusive with <see cref="PaymentMethodId"/>.</summary>
    public CardInput? Card { get; set; }
    /// <summary>Id of one of the caller's saved cards.</summary>
    public int? PaymentMethodId { get; set; }
}

public record RefundBody(decimal? Amount, string? IdempotencyKey, string? Reason);

public record PaymentMethodView(int PaymentMethodId, string Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record RefundView(int? RefundRowId, string? RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentView(
    string Status, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? VoidStatus, string? CardBrand, string? CardLast4, string? LastError,
    List<RefundView> Refunds);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    List<OrderLineView> Items, PaymentView? Payment);

public record RefundResult(int OrderId, string? RefundId, string Status, decimal Amount, decimal RefundedTotal, decimal RemainingRefundable, string IdempotencyKey);
