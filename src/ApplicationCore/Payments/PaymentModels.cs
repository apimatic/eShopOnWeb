using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class OrderDetails
{
    public OrderDetails(Order order, IReadOnlyList<PaymentRefund> refunds)
    {
        Order = order;
        Refunds = refunds;
    }

    public Order Order { get; }
    public IReadOnlyList<PaymentRefund> Refunds { get; }
}

public class RefundResult
{
    public RefundResult(
        PaymentRefund refund,
        Order order,
        decimal totalRefunded,
        decimal remainingRefundable,
        bool idempotentReplay)
    {
        Refund = refund;
        Order = order;
        TotalRefunded = totalRefunded;
        RemainingRefundable = remainingRefundable;
        IdempotentReplay = idempotentReplay;
    }

    public PaymentRefund Refund { get; }
    public Order Order { get; }
    public decimal TotalRefunded { get; }
    public decimal RemainingRefundable { get; }
    public bool IdempotentReplay { get; }
}

public class ReconciliationTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public int? MatchedOrderId { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public List<string> TransactionIds { get; set; } = new();
}

public class ReconciliationSummary
{
    [JsonPropertyName("paypalTransactionCount")]
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedOrderCount { get; set; }
    [JsonPropertyName("unmatchedPaypalTransactionCount")]
    public int UnmatchedPayPalTransactionCount { get; set; }
    public int UnmatchedOrderCount { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
    [JsonPropertyName("paypalTransactions")]
    public List<ReconciliationTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> EshopOrders { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    [JsonPropertyName("unmatchedPaypalTransactions")]
    public List<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
    [JsonPropertyName("paypalOnly")]
    public List<ReconciliationTransaction> PayPalOnly => UnmatchedPayPalTransactions;
    public List<ReconciliationOrder> EshopOnly => UnmatchedOrders;
    public List<ReconciliationMatch> MatchedOrders => Matched;
    public ReconciliationSummary Summary { get; set; } = new();
}
