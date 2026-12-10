using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

public class CreateOrderItem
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

public class PayOrderCommand
{
    public CardPaymentDetails? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

public record OrderSummaryDto(
    int OrderId,
    DateTimeOffset OrderDate,
    decimal Total,
    string OrderStatus,
    int ItemCount,
    PaymentStateDto? Payment);

public record PaymentStateDto(
    int OrderId,
    string OrderStatus,
    string PaymentStatus,
    string Currency,
    decimal Amount,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount);

public record RefundDto(
    int OrderId,
    string RefundId,
    decimal Amount,
    string Currency,
    string Status);

public record SavedCardDto(
    int PaymentMethodId,
    string? Brand,
    string? Last4,
    string? Expiry);

public record ReconciliationItem(
    string? PayPalTransactionId,
    string? PayPalReferenceId,
    string? EventCode,
    string? Status,
    decimal Amount,
    decimal Fee,
    string Currency,
    DateTimeOffset? InitiatedAt,
    int? MatchedOrderId,
    string MatchStatus);

public record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    string Currency,
    int PagesRead,
    int TotalPages,
    bool Truncated,
    IReadOnlyList<ReconciliationItem> Items);
