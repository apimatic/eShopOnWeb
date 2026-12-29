using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CardBillingAddressRequest
{
    public string? CountryCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
}

/// <summary>Card details as received. Never logged, never stored.</summary>
public class CardRequestModel
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public CardBillingAddressRequest? BillingAddress { get; set; }

    public override string ToString() => "CardRequestModel { redacted }";
}

public class PaymentRefundView
{
    public string? RefundId { get; set; }
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public string IdempotencyKey { get; set; } = "";
}

public class OrderPaymentView
{
    public string Status { get; set; } = "";
    public string? PaymentMethodId { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public List<PaymentRefundView> Refunds { get; set; } = new();
    public string? LastError { get; set; }
}

public class OrderLineView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class OrderView
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "";
    public string Status { get; set; } = "";
    public List<OrderLineView> Items { get; set; } = new();
    public OrderPaymentView Payment { get; set; } = new();
}

public class RefundResultView
{
    public string? RefundId { get; set; }
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public OrderView Order { get; set; } = new();
}

public class SavedCardView
{
    public string PaymentMethodId { get; set; } = "";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    /// <summary>Safe text for the shopper to recognise the card, e.g. "VISA ending 1111, expires 2030-12".</summary>
    public string Description { get; set; } = "";
}

public class ReconciliationEntry
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? Date { get; set; }
    public int? OrderId { get; set; }
    public string? Note { get; set; }
}

public class EshopOnlyEntry
{
    public int OrderId { get; set; }
    public string Status { get; set; } = "";
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> RefundIds { get; set; } = new();
}

public class TruncatedWindow
{
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public int LastPageRead { get; set; }
    public int TotalPages { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>false when the whole range could not be read (time budget exhausted): see TruncatedWindows.</summary>
    public bool Complete { get; set; } = true;
    public List<TruncatedWindow> TruncatedWindows { get; set; } = new();
    public int PayPalTransactionCount { get; set; }
    public List<ReconciliationEntry> Matched { get; set; } = new();
    public List<ReconciliationEntry> PayPalOnly { get; set; } = new();
    public List<EshopOnlyEntry> EshopOnly { get; set; } = new();
}
