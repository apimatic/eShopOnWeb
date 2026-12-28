using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

// ---- requests ----

public class OrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderRequest
{
    public List<OrderItemInput>? Items { get; set; }
    public ShipToAddressInput? ShipToAddress { get; set; }
}

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2 (defaults to US).</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details. Held in memory for the duration of one request only; never persisted or logged.</summary>
public class CardInput
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput(redacted)";
}

public class PayOrderRequest
{
    /// <summary>One-off card payment…</summary>
    public CardInput? Card { get; set; }
    /// <summary>…or the id of one of the shopper's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
    /// <summary>Optional: if supplied it must equal the order total.</summary>
    public decimal? Amount { get; set; }
}

public class RefundOrderRequest
{
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class SaveCardRequest : CardInput { }

// ---- responses ----

public class OrderItemView
{
    public int CatalogItemId { get; set; }
    public string? ProductName { get; set; }
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class AuthorizationView
{
    public string? Id { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
}

public class CaptureView
{
    public string? Id { get; set; }
    public string? Status { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class RefundView
{
    public string? RefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class PaymentView
{
    public string? Instrument { get; set; }
    public string? PayPalOrderId { get; set; }
    public AuthorizationView? Authorization { get; set; }
    public CaptureView? Capture { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
}

public class OrderView
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    /// <summary>AwaitingPayment, Authorized, Fulfilled, Cancelled, PartiallyRefunded, Refunded.</summary>
    public string Status { get; set; } = "";
    public List<OrderItemView> Items { get; set; } = new();
    public PaymentView? Payment { get; set; }
}

public class RefundResult
{
    public string RefundId { get; set; } = "";
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public OrderView Order { get; set; } = new();
}

public class SavedCardView
{
    public string PaymentMethodId { get; set; } = "";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    /// <summary>Safe, human-recognisable description, e.g. "VISA ending 1111 (exp 2030-12)".</summary>
    public string Description { get; set; } = "";
}

public class ReconciliationTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Fee { get; set; }
    public string? Currency { get; set; }
    public string? InitiatedAt { get; set; }
    public string? CustomField { get; set; }
    /// <summary>The eShop order this PayPal record was matched to; null when eShop does not know it.</summary>
    public int? MatchedOrderId { get; set; }
    public string? MatchedOn { get; set; }
}

public class ReconciliationOrderEntry
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = "";
    public string? PayPalId { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset? At { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationTransaction> PayPalTransactions { get; set; } = new();
    /// <summary>PayPal transactions eShop has no order/capture/refund for.</summary>
    public List<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    /// <summary>eShop captures/refunds in the range PayPal's report does not list (reporting may lag).</summary>
    public List<ReconciliationOrderEntry> UnmatchedOrderEntries { get; set; } = new();
    public int MatchedCount { get; set; }
    public int PagesRead { get; set; }
    public int WindowsRead { get; set; }
    /// <summary>True if the walk stopped early (page cap or a failed window): the lists are then incomplete.</summary>
    public bool Truncated { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? LedgerLastRefreshed { get; set; }
}
