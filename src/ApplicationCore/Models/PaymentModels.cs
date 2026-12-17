using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public class CreateOrderItemModel
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CardBillingAddressModel
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardDetailsModel
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public CardBillingAddressModel? BillingAddress { get; set; }
}

public class PayOrderModel
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsModel? Card { get; set; }
}

public class RefundResult
{
    public RefundResult(
        Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order order,
        Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderRefund refund,
        bool alreadyExisted)
    {
        Order = order;
        Refund = refund;
        AlreadyExisted = alreadyExisted;
    }

    public Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order Order { get; }
    public Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderRefund Refund { get; }
    public bool AlreadyExisted { get; }
}

public class PayPalTransactionRecord
{
    public string TransactionId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? EventCode { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceType { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public decimal? Net { get; set; }
    public DateTimeOffset? TransactionDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? Subject { get; set; }
    public string? PayerEmail { get; set; }
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PaypalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public string? InvoiceId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> RefundIds { get; set; } = new();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public List<string> TransactionIds { get; set; } = new();
}

public class ReconciliationSummary
{
    public int PaypalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public int MatchedCount { get; set; }
    public int UnmatchedPaypalTransactionCount { get; set; }
    public int UnmatchedEshopOrderCount { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionRecord> PaypalTransactions { get; set; } = new();
    public List<ReconciliationOrder> EshopOrders { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<PayPalTransactionRecord> UnmatchedPaypalTransactions { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedEshopOrders { get; set; } = new();
    public ReconciliationSummary Summary { get; set; } = new();
}
