using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

public sealed class CardDetails
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public CardAddress? BillingAddress { get; set; }
}

public sealed class CardAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class PlaceOrderItem
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class PlaceOrderAddress
{
    public string Street { get; set; } = "123 Main St.";
    public string City { get; set; } = "Kent";
    public string State { get; set; } = "OH";
    public string Country { get; set; } = "United States";
    public string ZipCode { get; set; } = "44240";
}

public sealed class PayOrderCommand
{
    public CardDetails? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

public sealed class SavedCardView
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CardType { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RefundView
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PaymentView
{
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? FeeAmount { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal? RemainingRefundableAmount { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}

public sealed class OrderView
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatuses.AwaitingPayment;
    public PaymentView? Payment { get; set; }
    public List<OrderLineView> Items { get; set; } = new();
}

public sealed class OrderLineView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public sealed class RefundResult
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal RefundedTotal { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public PaymentView? Payment { get; set; }
}

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<ReconciliationPayPalTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationEShopOrder> EShopOrders { get; set; } = new();
    public List<ReconciliationPayPalTransaction> PayPalOnly { get; set; } = new();
    public List<ReconciliationEShopOrder> EShopOnly { get; set; } = new();
    public int PagesFetched { get; set; }
    public bool Truncated { get; set; }
}

public sealed class ReconciliationPayPalTransaction
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? InitiationDate { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Fee { get; set; }
    public string? Currency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = "PayPalOnly";
}

public sealed class ReconciliationEShopOrder
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string MatchStatus { get; set; } = "EShopOnly";
}

public sealed class PaymentOperationException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    public PaymentOperationException(int statusCode, string message, string? code = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
