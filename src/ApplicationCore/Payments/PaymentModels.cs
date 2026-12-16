using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record OrderItemInput(int CatalogItemId, int Quantity);

public sealed class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class PaymentCardInput
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ShippingAddressInput? BillingAddress { get; set; }
}

public sealed class OrderWithPayment
{
    public Order Order { get; set; } = null!;
    public Payment? Payment { get; set; }
}

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public List<ReconciliationTransaction> Transactions { get; set; } = new();
    public List<ReconciliationOrder> EshopOrders { get; set; } = new();
    public List<ReconciliationTransaction> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrder> EshopOnly { get; set; } = new();
    public List<ReconciliationMatch> Matches { get; set; } = new();
}

public sealed class ReconciliationTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal FeeAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched => MatchedOrderId.HasValue;
}

public sealed class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedTransactionIds { get; set; } = new();
    public bool Matched => MatchedTransactionIds.Count > 0;
}

public sealed class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> TransactionIds { get; set; } = new();
}
