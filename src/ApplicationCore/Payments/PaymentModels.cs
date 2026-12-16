using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

public class CardInput
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderItemInput
{
    public int CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
}

public class CreateOrderInput
{
    public List<CreateOrderItemInput>? Items { get; set; }
    public List<CreateOrderItemInput>? OrderItems { get; set; }
    public ShippingAddressInput? ShippingAddress { get; set; }
}

public class PayOrderInput : CardInput
{
    public CardInput? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
}

public class SavePaymentMethodInput : CardInput
{
    public CardInput? Card { get; set; }
}

public class RefundOrderInput
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
}

public sealed class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal => UnitPrice * Units;
}

public sealed class RefundDto
{
    public string? RefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class OrderDto
{
    public int OrderId { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public decimal Total { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public List<RefundDto> Refunds { get; set; } = new();
}

public sealed class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PayPalTransactionDto
{
    public string? TransactionId { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? Amount { get; set; }
    public string? Currency { get; set; }
    public string? FeeAmount { get; set; }
    public string? InitiationDate { get; set; }
    public string? UpdatedDate { get; set; }
    public int? MatchedOrderId { get; set; }
}

public sealed class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public decimal Total { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> MatchedTransactionIds { get; set; } = new();
}

public sealed class ReconciliationReport
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public int PaypalTransactionCount { get; set; }
    public List<PayPalTransactionDto> PaypalTransactions { get; set; } = new();
    public List<PayPalTransactionDto> MatchedTransactions { get; set; } = new();
    public List<PayPalTransactionDto> UnmatchedPaypalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> EshopOrders { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedOrders { get; set; } = new();
    public int PagesFetched { get; set; }
    public int? TotalPages { get; set; }
    public bool Truncated { get; set; }
}
