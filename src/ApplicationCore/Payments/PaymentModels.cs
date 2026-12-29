using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>Card details for a single request. Lives only in memory; never persisted or logged.</summary>
public sealed class CardDetails
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are also accepted).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }

    public override string ToString() => "CardDetails(redacted)";
}

public sealed class OrderLine
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class ShippingAddress
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class OrderItemView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public sealed class RefundView
{
    public int RefundId { get; set; }
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
}

public sealed class PaymentView
{
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal TotalRefunded { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public string? FailureReason { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}

public sealed class OrderView
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemView> Items { get; set; } = new();
    public PaymentView? Payment { get; set; }
}

public sealed class SavedCardView
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string LastDigits { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string Description { get; set; } = string.Empty;
}

public sealed class ReconciledEntry
{
    public string? PayPalTransactionId { get; set; }
    public string? PayPalEventCode { get; set; }
    public string? PayPalStatus { get; set; }
    public string? PayPalAmount { get; set; }
    public string? PayPalCurrency { get; set; }
    public string? PayPalDate { get; set; }
    public string? PayPalInvoiceId { get; set; }
    public int? OrderId { get; set; }
    public string? PayPalReference { get; set; }
}

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when any window or page could not be read or the time budget ended: the lists may be short.</summary>
    public bool Complete { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int PagesFetched { get; set; }
    public int Windows { get; set; }
    public string? LastRefreshed { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<ReconciledEntry> Matched { get; set; } = new();
    /// <summary>PayPal knows the transaction, eShop has no matching payment.</summary>
    public List<ReconciledEntry> PayPalOnly { get; set; } = new();
    /// <summary>eShop recorded a payment event in the range that PayPal's search did not return.</summary>
    public List<OrderView> EShopOnly { get; set; } = new();
}
