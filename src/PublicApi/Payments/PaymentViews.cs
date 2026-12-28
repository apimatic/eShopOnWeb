using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentView(
    string State,
    decimal Amount,
    string Currency,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CardBrand,
    string? CardLastDigits,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal TotalRefunded,
    decimal RefundableAmount,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(int OrderId, DateTimeOffset OrderDate, string Currency, decimal Total, string Status,
    IReadOnlyList<OrderItemView> Items, PaymentView Payment);

public record RefundResult(int OrderId, string RefundId, string Status, decimal Amount, bool Replayed, PaymentView Payment);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName, DateTimeOffset CreatedAt);

public record NewOrderItem(int CatalogItemId, int Quantity);
public record NewOrderAddress(string? Street, string? City, string? State, string? Country, string? ZipCode);
