using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class ReconciliationResult
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationTransaction> Transactions { get; set; } = new();
    public List<ReconciliationTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> Orders { get; set; } = new();
    public List<ReconciliationTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationTransaction> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
    public List<ReconciliationOrder> EshopOnly { get; set; } = new();
    public ReconciliationSummary Summary { get; set; } = new();
}

public sealed class ReconciliationSummary
{
    public int PayPalTransactionCount { get; set; }
    public int OrderCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int UnmatchedPayPalTransactionCount { get; set; }
    public int UnmatchedOrderCount { get; set; }
    public int PagesFetched { get; set; }
}

public sealed class ReconciliationTransaction
{
    public string TransactionId { get; set; } = string.Empty;

    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("paypalReferenceIdType")]
    public string? PayPalReferenceIdType { get; set; }

    public string? TransactionEventCode { get; set; }
    public string? TransactionStatus { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public DateTimeOffset? TransactionInitiationDate { get; set; }
    public DateTimeOffset? TransactionUpdatedDate { get; set; }
    public string? CustomField { get; set; }
    public string? InvoiceId { get; set; }
    public string? InstrumentType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string? MatchedBy { get; set; }
    public bool? AmountMatches { get; set; }
}

public sealed class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string? BuyerId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string? PaymentStatus { get; set; }

    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    public decimal? NetAmount { get; set; }
    public bool HasPayPalActivity { get; set; }
    public bool Matched { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
    public List<ReconciliationRefund> Refunds { get; set; } = new();
}

public sealed class ReconciliationRefund
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
