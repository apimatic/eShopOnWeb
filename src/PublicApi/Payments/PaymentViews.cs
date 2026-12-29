using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record AuthorizationView(string? Id, string? Status, decimal Amount, DateTimeOffset? ExpiresAt, DateTimeOffset? AuthorizedAt, DateTimeOffset? VoidedAt);
public record CaptureView(string? Id, string? Status, decimal? Amount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt);
public record RefundView(string? RefundId, string? Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record CardView(string? PaymentMethodId, string? Brand, string? LastDigits);

public record PaymentStateView(
    string PayPalOrderId,
    string Currency,
    AuthorizationView Authorization,
    CaptureView? Capture,
    IReadOnlyList<RefundView> Refunds,
    decimal RefundedTotal,
    decimal RefundableAmount,
    CardView? Card);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(
    int OrderId,
    string Status,
    decimal Total,
    string Currency,
    DateTimeOffset OrderDate,
    IReadOnlyList<OrderLineView> Items,
    PaymentStateView? Payment)
{
    public static decimal RefundedSum(Payment p) =>
        p.Refunds.Where(r => r.PayPalRefundId != null && IsLive(r.Status)).Sum(r => r.Amount);

    public static bool IsLive(string? status) =>
        !string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) && !string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    public static OrderView From(Order order, Payment? payment, string currency)
    {
        PaymentStateView? state = null;
        if (payment != null)
        {
            var refunded = RefundedSum(payment);
            var refundable = payment.CapturedAmount.HasValue ? Math.Max(0, payment.CapturedAmount.Value - refunded) : 0m;
            state = new PaymentStateView(
                payment.PayPalOrderId,
                payment.Currency,
                new AuthorizationView(payment.AuthorizationId, payment.AuthorizationStatus, payment.AuthorizedAmount, payment.AuthorizationExpiresAt, payment.AuthorizedAt, payment.VoidedAt),
                payment.CaptureId == null ? null : new CaptureView(payment.CaptureId, payment.CaptureStatus, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount, payment.CapturedAt),
                payment.Refunds.Where(r => r.PayPalRefundId != null).OrderBy(r => r.CreatedAt)
                    .Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList(),
                refunded,
                refundable,
                payment.CardLastDigits == null && payment.PaymentMethodId == null ? null : new CardView(payment.PaymentMethodId, payment.CardBrand, payment.CardLastDigits));
        }

        return new OrderView(
            order.Id,
            order.Status.ToString(),
            order.Total(),
            payment?.Currency ?? currency,
            order.OrderDate,
            order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            state);
    }
}
