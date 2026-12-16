using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record OrderLineRequest(int CatalogItemId, int Quantity);

public sealed record PayOrderData(int? PaymentMethodId, CardDetails? Card);

public sealed record PayOrderResult(Order Order, string? CardBrand, string? CardLast4, bool AlreadyAuthorized);

public sealed record FulfilOrderResult(Order Order, bool AlreadyFulfilled);

public sealed record ReconciliationTransactionLine(
    PayPalTransaction Transaction,
    int? MatchedOrderId,
    string? MatchedRefundId,
    string MatchReason);

public sealed record ReconciliationOrderLine(
    int OrderId,
    string BuyerId,
    DateTimeOffset OrderDate,
    decimal Total,
    string Currency,
    string PaymentStatus,
    string FulfillmentStatus,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? CaptureId,
    decimal? CapturedAmount,
    decimal RefundedAmount,
    bool MatchedInPayPal);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    int PayPalReportedTotalItems,
    IReadOnlyList<ReconciliationTransactionLine> PayPalTransactions,
    IReadOnlyList<ReconciliationOrderLine> Orders,
    IReadOnlyList<ReconciliationTransactionLine> PayPalOnlyTransactions,
    IReadOnlyList<ReconciliationOrderLine> EshopOnlyOrders);
