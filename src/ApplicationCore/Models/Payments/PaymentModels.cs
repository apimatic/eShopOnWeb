using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

public record CreateOrderItemInput(int CatalogItemId, int Quantity);

public record CardBillingAddressInput(
    string? Line1,
    string? Line2,
    string? City,
    string? State,
    string? PostalCode,
    string? CountryCode);

public record CardDetailsInput(
    string Name,
    string Number,
    string Expiry,
    string SecurityCode,
    string? Brand,
    CardBillingAddressInput? BillingAddress);

public record PayOrderInput(CardDetailsInput? Card, int? SavedPaymentMethodId);

public record PayPalTransactionRecord(
    string? TransactionId,
    string? PayPalReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    string? InitiationDate,
    decimal? Amount,
    string? Currency,
    decimal? FeeAmount,
    string? InvoiceId,
    string? CustomField,
    string? InstrumentType,
    string? InstrumentSubType,
    int? MatchedOrderId);

public class EshopOrderReconciliationRecord
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalAuthorizationId { get; set; }
    public string? CapturedPaymentId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public bool Matched { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    public List<EshopOrderReconciliationRecord> EshopOrders { get; set; } = new();
    public List<PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = new();
    public List<EshopOrderReconciliationRecord> UnmatchedEshopOrders { get; set; } = new();
    public bool Truncated { get; set; }
    public int PagesFetched { get; set; }
    public int? TotalPages { get; set; }
    public bool PayPalReturnedNoTransactions { get; set; }
    public string? Note { get; set; }
}
