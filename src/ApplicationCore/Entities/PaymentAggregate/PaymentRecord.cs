using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRecord : BaseEntity
{
    private readonly List<RefundRecord> _refunds = new List<RefundRecord>();

    #pragma warning disable CS8618
    private PaymentRecord() { }
    #pragma warning restore CS8618

    public PaymentRecord(int orderId, string buyerId, decimal amount, string currency, string invoiceId)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Amount = amount;
        Currency = currency;
        InvoiceId = invoiceId;
        Status = PaymentStatus.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string InvoiceId { get; private set; }
    public PaymentStatus Status { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyCollection<RefundRecord> Refunds => _refunds.AsReadOnly();

    public void SetPayPalOrder(string paypalOrderId)
    {
        PayPalOrderId = paypalOrderId;
        Touch();
    }

    public void SetAuthorization(string authorizationId, string status, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        LastError = null;
        if (Status == PaymentStatus.AwaitingPayment || Status == PaymentStatus.Failed)
        {
            Status = PaymentStatus.Authorized;
        }
        Touch();
    }

    public void SetAuthorizationStatus(string status)
    {
        AuthorizationStatus = status;
        Touch();
    }

    public void SetCapture(string captureId, string status, decimal capturedAmount, decimal paypalFee, decimal netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = status;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        LastError = null;
        if (RefundedAmount <= 0)
        {
            Status = PaymentStatus.Captured;
        }
        else if (RefundedAmount < capturedAmount)
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
        else
        {
            Status = PaymentStatus.Refunded;
        }
        Touch();
    }

    public void MarkCancelled()
    {
        Status = PaymentStatus.Cancelled;
        if (!string.IsNullOrEmpty(AuthorizationStatus))
        {
            AuthorizationStatus = "VOIDED";
        }
        LastError = null;
        Touch();
    }

    public void MarkFailed(string error)
    {
        Status = PaymentStatus.Failed;
        LastError = error;
        Touch();
    }

    public RefundRecord AddRefund(string paypalRefundId, string idempotencyKey, decimal amount, string status, string? note)
    {
        var refund = new RefundRecord(Id, paypalRefundId, idempotencyKey, amount, status, note);
        _refunds.Add(refund);
        RefundedAmount += amount;
        var captured = CapturedAmount ?? Amount;
        if (RefundedAmount >= captured)
        {
            Status = PaymentStatus.Refunded;
            if (CapturedAmount.HasValue) CaptureStatus = "REFUNDED";
        }
        else if (RefundedAmount > 0)
        {
            Status = PaymentStatus.PartiallyRefunded;
            if (CapturedAmount.HasValue) CaptureStatus = "PARTIALLY_REFUNDED";
        }
        Touch();
        return refund;
    }

    public void AttachRefund(RefundRecord refund)
    {
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        var captured = CapturedAmount ?? Amount;
        if (RefundedAmount >= captured)
        {
            Status = PaymentStatus.Refunded;
            if (CapturedAmount.HasValue) CaptureStatus = "REFUNDED";
        }
        else if (RefundedAmount > 0)
        {
            Status = PaymentStatus.PartiallyRefunded;
            if (CapturedAmount.HasValue) CaptureStatus = "PARTIALLY_REFUNDED";
        }
        Touch();
    }

    public decimal RefundableAmount()
    {
        var captured = CapturedAmount ?? 0m;
        var remaining = captured - RefundedAmount;
        return remaining < 0m ? 0m : remaining;
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

