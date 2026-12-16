using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public class CardAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardDetailsInput
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public CardAddressInput? BillingAddress { get; set; }
}

public class OrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ReconciliationTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalAuthorizationId { get; set; }
    public string? PayPalCaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public IReadOnlyList<string> PayPalRefundIds { get; set; } = Array.Empty<string>();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string MatchReason { get; set; } = string.Empty;
}

public class ReconciliationResult
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public IReadOnlyList<ReconciliationTransaction> PayPalTransactions { get; set; } = Array.Empty<ReconciliationTransaction>();
    public IReadOnlyList<ReconciliationOrder> EshopOrders { get; set; } = Array.Empty<ReconciliationOrder>();
    public IReadOnlyList<ReconciliationMatch> Matched { get; set; } = Array.Empty<ReconciliationMatch>();
    public IReadOnlyList<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = Array.Empty<ReconciliationTransaction>();
    public IReadOnlyList<ReconciliationOrder> UnmatchedOrders { get; set; } = Array.Empty<ReconciliationOrder>();
}
