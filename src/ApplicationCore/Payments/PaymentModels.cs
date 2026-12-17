using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record CreateOrderItem(int CatalogItemId, int Quantity);

public sealed record BillingAddressDetails(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string? CountryCode);

public sealed record CardDetails(
    string Number,
    string Expiry,
    string SecurityCode,
    string Name,
    BillingAddressDetails? BillingAddress);

public sealed record PayOrderCommand(int? PaymentMethodId, CardDetails? Card);

public sealed record RefundOutcome(PaymentRefund Refund, Order Order);

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationPayPalTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatchedRecord> Matched { get; set; } = new();
    public List<ReconciliationPayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderRecord> UnmatchedOrders { get; set; } = new();
    public ReconciliationSummary Summary { get; set; } = new();
}

public sealed class ReconciliationPayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public string? TransactionDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public int? MatchedOrderId { get; set; }
}

public sealed class ReconciliationMatchedRecord
{
    public int OrderId { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string? FulfilmentStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PaymentReference { get; set; }
    public List<ReconciliationPayPalTransaction> Transactions { get; set; } = new();
}

public sealed class ReconciliationOrderRecord
{
    public int OrderId { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PaymentReference { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public decimal RefundedAmount { get; set; }
}

public sealed class ReconciliationSummary
{
    public int PayPalTransactionCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int UnmatchedPayPalTransactionCount { get; set; }
    public int MatchedOrderCount { get; set; }
    public int UnmatchedOrderCount { get; set; }
}
