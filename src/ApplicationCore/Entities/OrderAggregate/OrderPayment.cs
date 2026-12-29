using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// What PayPal owns about an order's payment: ids and last-known status of the hold, the capture and the
/// refunds. Never contains card data.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; private set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Bumped after a definitive refusal so the next attempt uses fresh PayPal request ids.</summary>
    public int Attempt { get; set; }

    public string? PayPalOrderId { get; set; }
    /// <summary>Saved card used to pay (if any). Informational.</summary>
    public string? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    private readonly List<OrderRefund> _refunds = new();
    public IReadOnlyCollection<OrderRefund> Refunds => _refunds.AsReadOnly();

    private OrderPayment() { }

    public OrderPayment(string currency, decimal amount)
    {
        Currency = currency;
        Amount = amount;
    }

    public void AddRefund(OrderRefund refund) => _refunds.Add(refund);
    public void RemoveRefund(OrderRefund refund) => _refunds.Remove(refund);

    /// <summary>Refunded (or being refunded) amount: everything except refunds PayPal failed or cancelled.</summary>
    public decimal RefundedAmount() => _refunds.Where(r => r.CountsAgainstCapture()).Sum(r => r.Amount);

    public decimal RefundableAmount() => (CapturedAmount ?? 0m) - RefundedAmount();
}
