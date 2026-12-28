using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}

public class RefundView
{
    public string? RefundId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentView
{
    public string State { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? PaymentMethodId { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}

public class OrderView
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderLineView> Items { get; set; } = new();
    public PaymentView? Payment { get; set; }

    public static OrderView From(Order order, string currency)
    {
        var p = order.Payment;
        return new OrderView
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = p?.Currency is { Length: > 0 } c ? c : currency,
            Items = order.OrderItems.Select(i => new OrderLineView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
            }).ToList(),
            Payment = p is null ? null : new PaymentView
            {
                State = order.Status.ToString(),
                Currency = p.Currency,
                Amount = p.Amount,
                PayPalOrderId = p.PayPalOrderId,
                AuthorizationId = p.AuthorizationId,
                AuthorizationStatus = p.AuthorizationStatus,
                AuthorizedAt = p.AuthorizationCreatedAt,
                AuthorizationExpiresAt = p.AuthorizationExpiresAt,
                ReauthorizationCount = p.ReauthorizationCount,
                CaptureId = p.CaptureId,
                CaptureStatus = p.CaptureStatus,
                CapturedAmount = p.CapturedAmount,
                PayPalFee = p.PayPalFee,
                NetAmount = p.NetAmount,
                CapturedAt = p.CapturedAt,
                RefundedAmount = p.RefundedAmount,
                RefundableAmount = Math.Max(0, (p.CapturedAmount ?? 0) - p.RefundedAmount),
                CardBrand = p.CardBrand,
                CardLast4 = p.CardLast4,
                PaymentMethodId = p.PaymentMethodId,
                Refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView
                {
                    RefundId = r.PayPalRefundId,
                    Amount = r.Amount,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    CreatedAt = r.CreatedAt,
                }).ToList(),
            },
        };
    }
}
