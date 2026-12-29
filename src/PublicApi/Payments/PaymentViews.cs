using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string? RefundId, string IdempotencyKey, decimal Amount, string Status, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset CreatedAt);

public record PaymentView(
    string State, decimal Amount, string Currency,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt,
    decimal RefundedAmount, decimal RefundableAmount, string? PaymentMethodId, IReadOnlyList<RefundView> Refunds)
{
    public static decimal Refunded(Payment p) =>
        p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    public static PaymentView From(Payment p, string? publicPaymentMethodId = null)
    {
        var refunded = Refunded(p);
        var refundable = p.State == PaymentState.Captured ? Math.Max(0m, (p.CapturedAmount ?? p.Amount) - refunded) : 0m;
        return new PaymentView(p.State.ToString(), p.Amount, p.Currency, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt,
            refunded, refundable, publicPaymentMethodId ?? p.PaymentMethodId,
            p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.RefundId, r.IdempotencyKey, r.Amount, r.Status, r.PayPalFee, r.NetAmount, r.CreatedAt)).ToList());
    }
}

public record OrderView(int OrderId, string BuyerId, string Status, string PaymentStatus, decimal Total, string Currency,
    DateTimeOffset OrderDate, IReadOnlyList<OrderItemView> Items, PaymentView? Payment)
{
    public static OrderView From(Order o, Payment? p, string currency)
    {
        var status = o.Status.ToString();
        var payStatus = p == null
            ? (o.Status == OrderStatus.Legacy ? "None" : "AwaitingPayment")
            : p.State == PaymentState.Captured
                ? (PaymentView.Refunded(p) <= 0 ? "Captured" : PaymentView.Refunded(p) >= (p.CapturedAmount ?? p.Amount) ? "Refunded" : "PartiallyRefunded")
                : p.State == PaymentState.Pending ? "AwaitingPayment" : p.State.ToString();
        return new OrderView(o.Id, o.BuyerId, status, payStatus, o.Total(), p?.Currency ?? currency, o.OrderDate,
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            p == null ? null : PaymentView.From(p));
    }
}

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, string Description, DateTimeOffset CreatedAt)
{
    public static SavedCardView From(PaymentMethod m) => new(m.PublicId, m.Brand, m.LastDigits, m.Expiry, m.NameOnCard,
        $"{m.Brand ?? "Card"} ending in {m.LastDigits ?? "????"}" + (m.Expiry != null ? $" (expires {m.Expiry})" : ""), m.CreatedAt);
}
