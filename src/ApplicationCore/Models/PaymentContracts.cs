using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public record OrderItemInput(int CatalogItemId, int Quantity);

public record BillingAddressInput(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string? CountryCode);

public record CardInput(
    string Number,
    string Expiry,
    string? SecurityCode,
    string CardholderName,
    BillingAddressInput BillingAddress);

public class PayPalTransactionRecord
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? TransactionEventCode { get; set; }
    public string? TransactionStatus { get; set; }
    public DateTimeOffset? TransactionInitiationDate { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? PayerEmail { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class ReconciliationMatch
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? TransactionEventCode { get; set; }
    public int OrderId { get; set; }
    public string? MatchReason { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = new();
    public List<Order> Orders { get; set; } = new();
    public List<Order> UnmatchedOrders { get; set; } = new();
}
