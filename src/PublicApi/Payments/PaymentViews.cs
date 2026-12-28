using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentView(
    string Currency, decimal Amount, string? CardBrand, string? CardLast4,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetProceeds, DateTimeOffset? CapturedAt,
    decimal RefundedAmount, IReadOnlyList<RefundView> Refunds);
public record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);

public static class PaymentViews
{
    public static OrderView ToView(Order order, IEnumerable<PaymentRefund> refunds, string currency)
    {
        var rs = refunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.CreatedAt).ToList();
        var p = order.Payment;
        PaymentView? pv = p is null ? null : new PaymentView(
            p.Currency, p.Amount, p.CardBrand, p.CardLast4, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizedAmount, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee,
            p.NetAmount, p.CapturedAt,
            rs.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount),
            rs.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.IdempotencyKey, r.CreatedAt)).ToList());
        return new OrderView(order.Id, order.Status.ToString(), order.OrderDate, order.PayableTotal(), p?.Currency ?? currency,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }
}
