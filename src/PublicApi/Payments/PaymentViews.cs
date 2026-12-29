using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record AuthorizationView(string? Id, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt);
public record CaptureView(string? Id, string? Status, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount);
public record RefundView(string? RefundId, string Status, decimal Amount);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderPaymentView(
    int OrderId,
    string Status,
    decimal Total,
    string Currency,
    AuthorizationView? Authorization,
    CaptureView? Capture,
    decimal RefundedAmount,
    IReadOnlyList<RefundView> Refunds);

public record MyOrderView(int OrderId, DateTimeOffset OrderDate, IReadOnlyList<OrderLineView> Items, OrderPaymentView Payment);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description);

public record ReconciliationRow(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, DateTimeOffset? Date, int? OrderId, string? Kind);
public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, string? Note,
    IReadOnlyList<ReconciliationRow> Matched,
    IReadOnlyList<ReconciliationRow> PayPalOnly,
    IReadOnlyList<ReconciliationRow> EShopOnly);
