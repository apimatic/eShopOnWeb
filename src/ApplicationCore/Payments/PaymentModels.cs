using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? CountryCode { get; set; }
    public string? PostalCode { get; set; }
}

public class CardDetailsInput
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString()
    {
        return "CardDetailsInput { Number = ****, SecurityCode = ***, Name = " + Name + " }";
    }
}

public class OrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class OrderItemInfo
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}

public class RefundInfo
{
    public int RefundId { get; set; }
    public int OrderId { get; set; }
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public System.DateTimeOffset CreatedAt { get; set; }
}

public class OrderResult
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public System.DateTimeOffset OrderDate { get; set; }
    public System.DateTimeOffset? FulfilledAt { get; set; }
    public System.DateTimeOffset? CancelledAt { get; set; }
    public List<OrderItemInfo> Items { get; set; } = new();
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public System.DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public List<RefundInfo> Refunds { get; set; } = new();
}

public class SavedPaymentMethodInfo
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public System.DateTimeOffset CreatedAt { get; set; }
}

public class PayPalTransactionInfo
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? FeeCurrency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? TransactionDate { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class ReconciliationResult
{
    public System.DateTimeOffset From { get; set; }
    public System.DateTimeOffset To { get; set; }
    public List<PayPalTransactionInfo> PayPalTransactions { get; set; } = new();
    public List<OrderResult> EshopOrders { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<PayPalTransactionInfo> UnmatchedPayPalTransactions { get; set; } = new();
    public List<OrderResult> UnmatchedEshopOrders { get; set; } = new();
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string? PayPalTransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public decimal? TransactionAmount { get; set; }
    public decimal OrderTotal { get; set; }
    public string? Status { get; set; }
}
