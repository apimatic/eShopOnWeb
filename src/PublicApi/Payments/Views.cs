using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string? RefundId, string IdempotencyKey, decimal Amount, string Status, DateTimeOffset CreatedAt);

public record PaymentView(
    string State,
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
    decimal RefundedAmount,
    decimal RefundableAmount,
    string? PaidWith,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(
    int OrderId,
    string Status,
    decimal Total,
    string Currency,
    DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemView> Items,
    PaymentView? Payment);

public record PaymentMethodView(string PaymentMethodId, string Brand, string LastDigits, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record RefundResultView(string? RefundId, int OrderId, string Status, decimal Amount, decimal RefundedAmount, decimal RefundableAmount, bool Replayed);
