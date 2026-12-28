using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record PlaceOrderInput(List<OrderLineInput>? Items);
public record CardDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressDto? BillingAddress);
public record BillingAddressDto(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);
public record PayInput(CardDto? Card, Guid? PaymentMethodId);
public record SaveCardInput(CardDto? Card);
public record RefundInput(decimal? Amount, string? IdempotencyKey);

public record AuthorizationView(string? Id, string? Status, decimal? Amount, DateTimeOffset? AuthorizedAt, DateTimeOffset? ExpiresAt);
public record CaptureView(string? Id, string? Status, decimal? Amount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt);
public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey);
public record PaymentView(string State, string Currency, string? PayPalOrderId, Guid? SavedPaymentMethodId,
    AuthorizationView? Authorization, CaptureView? Capture, List<RefundView> Refunds, decimal RefundedAmount, decimal RefundableAmount);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderView(int OrderId, string BuyerId, DateTimeOffset OrderDate, decimal Total, List<OrderLineView> Items, PaymentView Payment);
public record PaymentMethodView(Guid PaymentMethodId, string Brand, string LastDigits, string? Expiry, string Description);

public record ReconciledTransaction(string? TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency, decimal? Fee,
    DateTimeOffset? InitiatedAt, int? OrderId, string? OrderPaymentState, string? MatchedBy, bool? AmountMatchesOrder);
public record UnmatchedOrder(int OrderId, string PaymentState, string? PayPalOrderId, string? AuthorizationId, string? CaptureId, DateTimeOffset? ActivityAt);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int PayPalTransactionCount, int PagesFetched,
    List<ReconciledTransaction> Matched, List<ReconciledTransaction> PayPalOnly, List<UnmatchedOrder> EShopOnly, string? Note);
