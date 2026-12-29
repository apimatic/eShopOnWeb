using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineRequest(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<OrderLineRequest>? Items, ShipToRequest? ShipTo);
public record ShipToRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);

public record BillingAddressRequest(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

/// <summary>Card details used for a single request only; never persisted or logged.</summary>
public class CardDetails
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }      // YYYY-MM
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public override string ToString() => "CardDetails(redacted)";
}

public class PayRequest
{
    public CardDetails? Card { get; set; }
    public string? PaymentMethodId { get; set; }
    public decimal? Amount { get; set; }
}

public class RefundRequestBody
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public record PaymentMethodView(string PaymentMethodId, string Brand, string LastDigits, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record RefundView(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record PaymentView(
    string Status, string Currency, decimal Amount,
    string? PaymentMethodId, string? CardBrand, string? CardLastDigits,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, List<RefundView> Refunds);

public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, List<OrderLineView> Items, PaymentView Payment);

public record ReconTxn(string? TransactionId, string? ReferenceId, string? EventCode, string? Date, string? Amount, string? Currency, string? Fee, string? Status, string? InvoiceId, string? CustomField, int? OrderId);
public record ReconEshopRecord(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At);
public record ReconWindow(string From, string To, int PagesRead, int? TotalPages, bool Complete);
public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, List<ReconWindow> Windows, string? ReportedThrough,
    int PayPalTransactionCount, List<ReconTxn> Matched, List<ReconTxn> PayPalOnly, List<ReconEshopRecord> EshopOnly, List<string> Warnings);
