using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class CardDetails
{
    public string CardholderName { get; set; } = string.Empty;
    public string CardNumber { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public BillingAddress BillingAddress { get; set; } = new();
}

public class BillingAddress
{
    public string AddressLine1 { get; set; } = string.Empty;
    public string? AddressLine2 { get; set; }
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public string CountryCode { get; set; } = "US";
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class PaymentRequest
{
    public int? PaymentMethodId { get; set; }
    public CardDetails? Card { get; set; }
}

public class PayPalAuthorizationInfo
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAt { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? PayerActionUrl { get; set; }
}

public class PayPalCaptureInfo
{
    public string CaptureId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class PayPalRefundInfo
{
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalPaymentTokenInfo
{
    public string TokenId { get; set; } = string.Empty;
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
}

public class PayPalTransactionRecord
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal? Fee { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public IReadOnlyList<PayPalTransactionRecord> Transactions { get; set; } = Array.Empty<PayPalTransactionRecord>();
    public IReadOnlyList<ReconciliationMatch> Matched { get; set; } = Array.Empty<ReconciliationMatch>();
    public IReadOnlyList<PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = Array.Empty<PayPalTransactionRecord>();
    public IReadOnlyList<ReconciliationOrder> UnmatchedOrders { get; set; } = Array.Empty<ReconciliationOrder>();
    public IReadOnlyList<ReconciliationOrder> Orders { get; set; } = Array.Empty<ReconciliationOrder>();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string TransactionId { get; set; } = string.Empty;
    public string? EventCode { get; set; }
    public string? TransactionStatus { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalAuthorizationId { get; set; }
    public string? PayPalCaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public IReadOnlyList<string> MatchedTransactionIds { get; set; } = Array.Empty<string>();
}
