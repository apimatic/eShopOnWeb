using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentFlowException : Exception
{
    public int Status { get; }
    public PaymentFlowException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record OrderLineRequest(int CatalogItemId, int Quantity);
public record ShipToRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PlaceOrderRequest(List<OrderLineRequest>? Items, ShipToRequest? ShipTo);
public record CardRequestDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress)
{
    // Never print card data, even through a logged/serialized DTO.
    public override string ToString() => nameof(CardRequestDto) + " { ... }";
    protected virtual bool PrintMembers(System.Text.StringBuilder b) => false;
}
public record PayRequest(CardRequestDto? Card, Guid? PaymentMethodId);
public record RefundRequestDto(decimal? Amount, string? IdempotencyKey);

public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey);
public record PaymentView(
    string Status, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, Guid? PaymentMethodId, string? CardBrand, string? CardLast4,
    string? LastError, List<RefundView> Refunds);
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, List<OrderItemView> Items, PaymentView Payment);

public record PaymentMethodView(Guid PaymentMethodId, string? Brand, string? Last4, string? Expiry, DateTimeOffset CreatedAt);

public record ReconciliationEntry(string PayPalTransactionId, string? PayPalStatus, decimal PayPalAmount, string? Currency,
    string? EventCode, string? Date, string? InvoiceId, int? OrderId, string? Match);
public record EShopOnlyEntry(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset? At);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To,
    List<ReconciliationEntry> Matched, List<ReconciliationEntry> PayPalOnly, List<ReconciliationEntry> AmountMismatches,
    List<EShopOnlyEntry> EShopOnly, int PayPalTransactionCount, int WindowsSearched, int PagesRead,
    bool Complete, List<string> Warnings);
