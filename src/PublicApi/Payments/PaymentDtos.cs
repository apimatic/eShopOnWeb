using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    /// <summary>City.</summary>
    public string? AdminArea2 { get; set; }
    /// <summary>State / province.</summary>
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Card details as received from the shopper. Passed straight to PayPal; never persisted or logged.</summary>
public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are accepted too).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "[card details redacted]";

    public string CleanNumber => new string((Number ?? "").Where(char.IsDigit).ToArray());

    public string? NormalizedExpiry
    {
        get
        {
            var e = (Expiry ?? "").Trim();
            if (e.Length == 7 && e[4] == '-') return e;                       // YYYY-MM
            var parts = e.Split('/', '-');
            if (parts.Length == 2 && int.TryParse(parts[0], out var mm) && int.TryParse(parts[1], out var yy))
            {
                if (yy < 100) yy += 2000;
                return $"{yy:0000}-{mm:00}";
            }
            return null;
        }
    }

    public void Validate()
    {
        var n = CleanNumber;
        if (n.Length is < 12 or > 19) throw PaymentException.BadRequest("card.number is not a valid card number.");
        var exp = NormalizedExpiry;
        if (exp is null || !DateTime.TryParseExact(exp + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw PaymentException.BadRequest("card.expiry must be YYYY-MM.");
    }
}

public class PaymentSummary
{
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string? VoidStatus { get; set; }
    public string? PaymentMethodId { get; set; }
    public string? Card { get; set; }
    public decimal TotalRefunded { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}

public class RefundView
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string? OrderStatus { get; set; }
    public decimal? RemainingRefundable { get; set; }
}

public class OrderItemView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class OrderView
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemView> Items { get; set; } = new();
    public PaymentSummary? Payment { get; set; }

    public static OrderView From(Order order, string currency, OrderPayment? payment, IEnumerable<OrderRefund> refunds)
    {
        var refundList = refunds.OrderBy(r => r.CreatedAt).ToList();
        var view = new OrderView
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = payment?.Currency is { Length: > 0 } c ? c : currency,
            Items = order.OrderItems.Select(i => new OrderItemView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList(),
        };
        if (payment is not null)
        {
            view.Payment = new PaymentSummary
            {
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                AuthorizedAmount = payment.Amount,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                PayPalFee = payment.PayPalFee,
                NetAmount = payment.NetAmount,
                VoidStatus = payment.VoidStatus,
                PaymentMethodId = payment.PaymentMethodId,
                Card = payment.CardDescription,
                TotalRefunded = refundList.Where(r => PaymentService.CountsAsRefunded(r)).Sum(r => r.Amount),
                Refunds = refundList.Select(r => new RefundView
                {
                    RefundId = r.PayPalRefundId, OrderId = r.OrderId, Status = r.Status, Amount = r.Amount,
                    Currency = r.Currency, IdempotencyKey = r.IdempotencyKey, CreatedAt = r.CreatedAt
                }).ToList()
            };
        }
        return view;
    }
}

public class SavedCardView
{
    public string PaymentMethodId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    /// <summary>e.g. "Visa ending 1111, expires 2030-12".</summary>
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
