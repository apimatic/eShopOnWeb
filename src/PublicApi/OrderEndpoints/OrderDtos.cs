using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderDto
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemDto> Items { get; set; } = new();
    public PaymentDto? Payment { get; set; }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class PaymentDto
{
    public string Status { get; set; } = string.Empty;
    public string? PendingOperation { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public string? PayPalOrderId { get; set; }
    public AuthorizationDto? Authorization { get; set; }
    public CaptureDto? Capture { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class AuthorizationDto
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? OriginallyAuthorizedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
}

public class CaptureDto
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class RefundDto
{
    public string? RefundId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? PayPalStatus { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public string? FailureReason { get; set; }
}

public class AddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Card input. Never logged or stored; ToString is redacted.</summary>
public class CardInputDto
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CardInput(redacted)";

    public CardDetails ToCardDetails()
    {
        var number = PaymentInputValidator.NormaliseNumber(Number);
        var address = BillingAddress ?? throw new PaymentValidationException("billingAddress is required.");
        return new CardDetails(
            number,
            Expiry?.Trim() ?? string.Empty,
            SecurityCode?.Trim() ?? string.Empty,
            Name?.Trim() ?? string.Empty,
            new BillingAddress(
                address.Line1?.Trim() ?? string.Empty,
                address.Line2?.Trim(),
                address.City?.Trim() ?? string.Empty,
                address.State?.Trim(),
                address.PostalCode?.Trim() ?? string.Empty,
                address.CountryCode?.Trim().ToUpperInvariant() ?? string.Empty));
    }
}

public static class OrderMapping
{
    public static OrderDto ToDto(Order order, OrderPayment? payment, string currency) => new()
    {
        OrderId = order.Id,
        Status = order.Status.ToString(),
        OrderDate = order.OrderDate,
        Total = order.Total(),
        Currency = payment?.Currency ?? currency,
        Items = order.OrderItems.Select(i => new OrderItemDto
        {
            CatalogItemId = i.ItemOrdered.CatalogItemId,
            ProductName = i.ItemOrdered.ProductName,
            UnitPrice = i.UnitPrice,
            Units = i.Units,
        }).ToList(),
        Payment = payment is null ? null : ToDto(payment),
    };

    public static PaymentDto ToDto(OrderPayment p) => new()
    {
        Status = p.Status.ToString(),
        PendingOperation = p.PendingOperation?.ToString(),
        Amount = p.Amount,
        Currency = p.Currency,
        PaymentMethodId = p.PaymentMethodId,
        CardBrand = p.CardBrand,
        CardLastDigits = p.CardLastDigits,
        PayPalOrderId = p.ProviderOrderId,
        Authorization = p.AuthorizationId is null ? null : new AuthorizationDto
        {
            Id = p.AuthorizationId,
            Status = p.AuthorizationStatus,
            AuthorizedAt = p.AuthorizedAt,
            OriginallyAuthorizedAt = p.OriginalAuthorizationAt,
            ExpiresAt = p.AuthorizationExpiresAt,
            ReauthorizationCount = p.ReauthorizationCount,
        },
        Capture = p.CaptureId is null ? null : new CaptureDto
        {
            Id = p.CaptureId,
            Status = p.CaptureStatus,
            Amount = p.CapturedAmount,
            PayPalFee = p.ProviderFee,
            NetAmount = p.NetAmount,
            CapturedAt = p.CapturedAt,
        },
        Refunds = p.Refunds.OrderBy(r => r.RequestedAt).Select(ToDto).ToList(),
        RefundedAmount = p.RefundedAmount,
        RefundableAmount = p.RefundableAmount,
        LastError = p.LastError,
        UpdatedAt = p.UpdatedAt,
    };

    public static RefundDto ToDto(PaymentRefund r) => new()
    {
        RefundId = r.ProviderRefundId,
        IdempotencyKey = r.IdempotencyKey,
        Amount = r.Amount,
        Currency = r.Currency,
        Status = r.State.ToString(),
        PayPalStatus = r.ProviderStatus,
        RequestedAt = r.RequestedAt,
        FailureReason = r.FailureReason,
    };
}

public static class CallerIdentity
{
    /// <summary>The shopper's identity comes from the JWT (its name claim), never from the request.</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(user.Identity.Name)
            ? user.Identity.Name
            : throw new UnauthorizedAccessException("The token does not identify a user.");
}
