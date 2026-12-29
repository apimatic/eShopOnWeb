using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);

public record AddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public record PlaceOrderInput(List<OrderLineInput>? Items, AddressInput? ShipToAddress);

public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

/// <summary>Card details are accepted in-memory only and forwarded to PayPal; they are never persisted or logged.</summary>
public record CardInput(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);

public record PayInput(CardInput? Card, string? PaymentMethodId);

public record RefundInput(decimal? Amount, string? IdempotencyKey, string? Reason);

public record OrderLineDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundDto(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentDto(
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    decimal AuthorizedAmount,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    string Currency,
    string? CardBrand,
    string? CardLastDigits,
    List<RefundDto> Refunds);

public record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate, List<OrderLineDto> Items, PaymentDto? Payment)
{
    public int Id => OrderId;
}

public record PaymentMethodDto(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName);

public record PaymentMethodListDto(List<PaymentMethodDto> PaymentMethods, bool Truncated, int? TotalItems);
