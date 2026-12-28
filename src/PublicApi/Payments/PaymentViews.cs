using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PaymentRefundView(string? RefundId, string? Status, decimal Amount, DateTimeOffset CreatedAt);

public record PaymentView(
    string Currency, decimal Amount, string? PayPalOrderId,
    string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, string? CardBrand, string? CardLastDigits, string? PaymentMethodId,
    IReadOnlyList<PaymentRefundView> Refunds);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(
    int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, string Description);

public record ReconciliationLine(
    string Source, string State, string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, string? Date, int? OrderId, string? Detail);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, string? Reason, int WindowsRead, int PagesRead,
    string? LastRefreshedDatetime, int PayPalTransactions, int Matched, int UnknownToEShop, int NotVisibleAtPayPal,
    IReadOnlyList<ReconciliationLine> Lines);
