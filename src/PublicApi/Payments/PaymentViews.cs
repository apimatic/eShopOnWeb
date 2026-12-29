using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record CardView(string? Brand, string? Last4, string? Expiry);

public record RefundView(string? RefundId, string IdempotencyKey, string? Status, decimal Amount, DateTimeOffset CreatedAt);

public record PaymentView(
    string State,
    string Currency,
    decimal Total,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedTotal,
    decimal RefundableAmount,
    CardView? Card,
    Guid? SavedPaymentMethodId,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(int OrderId, DateTimeOffset OrderDate, string BuyerId, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView Payment);
