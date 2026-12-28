using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineRequest(int CatalogItemId, int Quantity);

public record AddressRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);

public record PlaceOrderRequest(List<OrderLineRequest>? Items, AddressRequest? ShipToAddress);

public record BillingAddressRequest(string? AddressLine1, string? AddressLine2, string? AdminArea1, string? AdminArea2, string? PostalCode, string? CountryCode);

/// <summary>Raw card details. Held in memory for one request only; never stored or logged.</summary>
public record CardRequestDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressRequest? BillingAddress)
{
    public override string ToString() => "CardRequestDto { redacted }";
}

public record PayRequest(string? PaymentMethodId, CardRequestDto? Card);

public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);

public record PlaceOrderResponse(Guid CorrelationId, int OrderId, decimal Total, string Currency, string PaymentState)
{
    public int Id => OrderId;
}

public record RefundView(string RefundId, decimal Amount, string Status, DateTimeOffset CreatedAt);

public record PaymentView(
    string State, decimal Amount, string Currency, string? PaymentSource,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, List<RefundView> Refunds);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, List<OrderItemView> Items, PaymentView Payment);

public record PaymentActionResponse(int OrderId, PaymentView Payment);

public record RefundResponse(string RefundId, int OrderId, decimal Amount, string Status, decimal RefundedTotal, string PaymentState);

public record SaveCardRequest(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressRequest? BillingAddress)
{
    public override string ToString() => "SaveCardRequest { redacted }";
}

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description);

public record ReconciliationEntry(string TransactionId, string? PayPalStatus, decimal? Amount, string? Currency, DateTimeOffset? Date,
    string? EventCode, int? OrderId, string? Kind);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsCovered, int PagesRead, int PayPalTransactionCount,
    DateTimeOffset? LastRefreshed, string? Note,
    List<ReconciliationEntry> Matched, List<ReconciliationEntry> PayPalOnly, List<ReconciliationEntry> EShopOnly);
