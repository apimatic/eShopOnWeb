using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public sealed class PlaceOrderRequest
{
    public List<PlaceOrderItem>? Items { get; set; }
    /// <summary>Optional; a neutral placeholder is used when omitted.</summary>
    public ShipToAddressDto? ShipToAddress { get; set; }
}
public sealed class PlaceOrderItem { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public sealed class ShipToAddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Card details exist only for the lifetime of the request; they are never stored or logged.</summary>
public sealed class CardDto
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    // Defence in depth: even an accidental {request} interpolation prints nothing sensitive.
    public override string ToString() => "CardDto(redacted)";
}

public sealed class PayRequest
{
    public CardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

public sealed class SavePaymentMethodRequest
{
    public CardDto? Card { get; set; }
}

public sealed class RefundOrderRequest
{
    /// <summary>Caller-supplied idempotency key (required).</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? Note { get; set; }
}

public sealed record RefundView(int OrderId, string? RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);

public sealed record PaymentView(
    string Status, string Currency, decimal Amount,
    string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, IReadOnlyList<RefundView> Refunds,
    string? CardBrand, string? CardLastDigits, string? SavedPaymentMethodId, string? LastError);

public sealed record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView Payment);

public sealed record PaymentMethodView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description);

public sealed record ReconciledTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    string? Amount, string? Currency, string? Date, string? InvoiceId, int? OrderId);

public sealed record MissingFromPayPal(int OrderId, string Kind, string? Id, decimal? Amount, DateTimeOffset At);

public sealed record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, IReadOnlyList<string> IncompleteReasons,
    string? DataFreshUntil, int WindowsRead, int PagesRead,
    IReadOnlyList<ReconciledTransaction> Matched, IReadOnlyList<ReconciledTransaction> InPayPalNotInEShop,
    IReadOnlyList<MissingFromPayPal> InEShopNotInPayPal);
