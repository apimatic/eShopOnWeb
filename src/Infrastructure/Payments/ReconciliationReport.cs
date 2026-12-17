using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedCount { get; set; }
    public List<ReconciliationTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<ReconciliationTransaction> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrder> EshopOnly { get; set; } = new();
    public List<ReconciliationOrder> EshopOrders { get; set; } = new();
}

public class ReconciliationTransaction
{
    public string? TransactionId { get; set; }
    public string? TransactionEventCode { get; set; }
    public string? Status { get; set; }
    public string? InitiationDate { get; set; }
    public string? UpdatedDate { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? FeeCurrency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? TransactionSubject { get; set; }
    public int? MatchedOrderId { get; set; }
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string? TransactionId { get; set; }
    public string? TransactionEventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string? Status { get; set; }
    public string? PaymentStatus { get; set; }
    public string? ProviderOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? RefundedAmount { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
}
