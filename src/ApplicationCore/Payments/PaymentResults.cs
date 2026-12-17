using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class CreateOrderResult
{
    public int OrderId { get; init; }
    public decimal Total { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string PaymentState { get; init; } = string.Empty;
}

public class PaymentResult
{
    public int OrderId { get; init; }
    public string PaymentState { get; init; } = string.Empty;
    public string Currency { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string? PayPalOrderId { get; init; }
    public string? AuthorizationId { get; init; }
    public string? AuthorizationStatus { get; init; }
    public string? AuthorizationExpirationTime { get; init; }
    public string? CaptureId { get; init; }
    public string? CaptureStatus { get; init; }
    public decimal? CapturedAmount { get; init; }
    public decimal? PayPalFee { get; init; }
    public decimal? NetAmount { get; init; }
    public decimal RefundedAmount { get; init; }
    public string? CardBrand { get; init; }
    public string? CardLast4 { get; init; }
}

public class RefundResult
{
    public string RefundId { get; init; } = string.Empty;
    public int OrderId { get; init; }
    public string Status { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
    public decimal RefundedAmount { get; init; }
    public string PaymentState { get; init; } = string.Empty;
}

public class MyOrderItemDto
{
    public string ProductName { get; init; } = string.Empty;
    public int Units { get; init; }
    public decimal UnitPrice { get; init; }
}

public class MyOrderDto
{
    public int OrderId { get; init; }
    public DateTimeOffset OrderDate { get; init; }
    public decimal Total { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string PaymentState { get; init; } = string.Empty;
    public string? PayPalOrderId { get; init; }
    public string? AuthorizationId { get; init; }
    public string? AuthorizationStatus { get; init; }
    public string? CaptureId { get; init; }
    public string? CaptureStatus { get; init; }
    public decimal? CapturedAmount { get; init; }
    public decimal? PayPalFee { get; init; }
    public decimal? NetAmount { get; init; }
    public decimal RefundedAmount { get; init; }
    public string? CardBrand { get; init; }
    public string? CardLast4 { get; init; }
    public List<MyOrderItemDto> Items { get; init; } = new();
}

public class SavedPaymentMethodResult
{
    public int PaymentMethodId { get; init; }
    public string? Brand { get; init; }
    public string? Last4 { get; init; }
    public string? Expiry { get; init; }
    public string? CardholderName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public class SavedPaymentMethodDto
{
    public int PaymentMethodId { get; init; }
    public string? Brand { get; init; }
    public string? Last4 { get; init; }
    public string? Expiry { get; init; }
    public string? CardholderName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public class ReconciliationMatchedDto
{
    public int OrderId { get; init; }
    public string PaymentState { get; init; } = string.Empty;
    public PayPalTransactionDto Transaction { get; init; } = new();
}

public class ReconciliationEshopOnlyDto
{
    public int OrderId { get; init; }
    public DateTimeOffset OrderDate { get; init; }
    public decimal Total { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string PaymentState { get; init; } = string.Empty;
    public string? PayPalOrderId { get; init; }
    public string? AuthorizationId { get; init; }
    public string? CaptureId { get; init; }
    public decimal RefundedAmount { get; init; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public bool IsComplete { get; init; }
    public int PagesFetched { get; init; }
    public int? TotalPages { get; init; }
    public int? TotalItems { get; init; }
    public List<PayPalTransactionDto> PayPalTransactions { get; init; } = new();
    public List<ReconciliationMatchedDto> Matched { get; init; } = new();
    public List<PayPalTransactionDto> PayPalOnly { get; init; } = new();
    public List<ReconciliationEshopOnlyDto> EshopOnly { get; init; } = new();
}
