using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public class CardBillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardDetails
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public CardBillingAddress? BillingAddress { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PayOrderCommand
{
    public int? PaymentMethodId { get; set; }
    public CardDetails? Card { get; set; }
}

public class RefundOperationResult
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public bool IdempotentReplay { get; set; }
}

public class ReconciliationTransactionItem
{
    public string? TransactionId { get; set; }
    public string? TransactionStatus { get; set; }
    public string? TransactionEventCode { get; set; }
    public decimal? TransactionAmount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public DateTimeOffset? TransactionInitiationDate { get; set; }
    public DateTimeOffset? TransactionUpdatedDate { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
    public string MatchStatus { get; set; } = "PayPalOnly";
}

public class ReconciliationOrderItem
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public string? InvoiceId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedTransactionIds { get; set; } = new();
    public bool Matched { get; set; }
    public string MatchStatus { get; set; } = "EshopOnly";
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationTransactionItem> PayPalTransactions { get; set; } = new();
    public List<ReconciliationTransactionItem> Transactions { get; set; } = new();
    public List<ReconciliationOrderItem> EshopOrders { get; set; } = new();
    public List<ReconciliationOrderItem> Orders { get; set; } = new();
    public List<ReconciliationTransactionItem> PayPalOnlyTransactions { get; set; } = new();
    public List<ReconciliationOrderItem> EshopOnlyOrders { get; set; } = new();
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedCount { get; set; }
    public int PayPalOnlyCount { get; set; }
    public int EshopOnlyCount { get; set; }
}
