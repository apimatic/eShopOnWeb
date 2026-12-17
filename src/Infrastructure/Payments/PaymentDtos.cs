using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class CardDetailsInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public class CreateOrderInput
{
    public List<CreateOrderItemInput> Items { get; set; } = new();
    public ShippingAddressInput? ShippingAddress { get; set; }
}

public class CreateOrderItemInput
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

public class PayOrderInput
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsInput? Card { get; set; }
}

public class RefundInput
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

public class OrderDto
{
    public int OrderId { get; set; }
    public string PaymentReference { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public ShippingAddressDto ShippingAddress { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public string? PaypalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizationHonorPeriodExpiresAt { get; set; }
    public bool AuthorizationReauthorized { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? PaymentFailureReason { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal { get; set; }
}

public class ShippingAddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public decimal? RefundedTotal { get; set; }
    public decimal? RemainingRefundableAmount { get; set; }
}

public class RefundResult
{
    public RefundDto Refund { get; set; } = new();
    public bool Created { get; set; }
}

public class SavedCardDto
{
    public int PaymentMethodId { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Provider { get; set; } = "PayPal";
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ReconciliationReportDto
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<ReconciliationTransactionDto> Transactions { get; set; } = new();
    public List<ReconciliationOrderDto> Orders { get; set; } = new();
    public List<ReconciliationTransactionDto> UnmatchedPaypalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedEshopOrders { get; set; } = new();
    public ReconciliationSummaryDto Summary { get; set; } = new();
}

public class ReconciliationSummaryDto
{
    public int TotalPaypalTransactions { get; set; }
    public int MatchedTransactions { get; set; }
    public int UnmatchedPaypalTransactions { get; set; }
    public int TotalEshopOrders { get; set; }
    public int MatchedEshopOrders { get; set; }
    public int UnmatchedEshopOrders { get; set; }
}

public class ReconciliationTransactionDto
{
    public string? TransactionId { get; set; }
    public string? PaypalReferenceId { get; set; }
    public string? PaypalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? InitiationDate { get; set; }
    public string? UpdatedDate { get; set; }
    public decimal? Amount { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? Currency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = "unmatched_paypal_only";
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string PaymentReference { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PaypalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedTransactionIds { get; set; } = new();
    public string MatchStatus { get; set; } = "unmatched_eshop_only";
}

