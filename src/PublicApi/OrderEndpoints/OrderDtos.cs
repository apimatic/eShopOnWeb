using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class AuthorizationDto
{
    public string? Id { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
}

public class CaptureDto
{
    public string? Id { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    /// <summary>PayPal's fee, as PayPal reported it on the capture.</summary>
    public decimal? PayPalFee { get; set; }
    /// <summary>Net proceeds to the merchant (amount minus PayPal's fee), as PayPal reported it.</summary>
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class RefundDto
{
    public int RefundId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? PayPalStatus { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static RefundDto From(PaymentRefund r) => new()
    {
        RefundId = r.Id,
        IdempotencyKey = r.IdempotencyKey,
        Status = r.Status.ToString(),
        Amount = r.Amount,
        Currency = r.Currency,
        PayPalRefundId = r.PayPalRefundId,
        PayPalStatus = r.PayPalStatus,
        FailureReason = r.FailureReason,
        CreatedAt = r.CreatedAt,
    };
}

public class PaymentDto
{
    public string Status { get; set; } = string.Empty;
    /// <summary>Set when a PayPal call's outcome is still unknown; repeating that request settles it.</summary>
    public string? UnsettledOperation { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public AuthorizationDto? Authorization { get; set; }
    public CaptureDto? Capture { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public string? FailureReason { get; set; }
    public string? PayPalDebugId { get; set; }

    public static PaymentDto From(Payment p) => new()
    {
        Status = p.Status.ToString(),
        UnsettledOperation = p.UnsettledOperation == UnsettledPaymentOperation.None ? null : p.UnsettledOperation.ToString(),
        Amount = p.Amount,
        Currency = p.Currency,
        Attempts = p.AttemptCount,
        PaymentMethodId = p.PaymentMethodId,
        CardBrand = p.CardBrand,
        CardLastDigits = p.CardLastDigits,
        PayPalOrderId = p.PayPalOrderId,
        InvoiceId = p.InvoiceId,
        Authorization = p.AuthorizationId is null ? null : new AuthorizationDto
        {
            Id = p.AuthorizationId,
            Status = p.AuthorizationStatus,
            AuthorizedAt = p.AuthorizedAt,
            ExpiresAt = p.AuthorizationExpiresAt,
            ReauthorizationCount = p.ReauthorizationCount,
        },
        Capture = p.CaptureId is null ? null : new CaptureDto
        {
            Id = p.CaptureId,
            Status = p.CaptureStatus,
            Amount = p.CapturedAmount,
            PayPalFee = p.PayPalFee,
            NetAmount = p.NetAmount,
            CapturedAt = p.CapturedAt,
        },
        RefundedAmount = p.RefundedAmount,
        RefundableAmount = p.RefundableAmount,
        Refunds = p.Refunds.OrderBy(r => r.Id).Select(RefundDto.From).ToList(),
        FailureReason = p.FailureReason,
        PayPalDebugId = p.PayPalDebugId,
    };
}

/// <summary>An order with its fulfilment and payment state.</summary>
public class OrderResponse : BaseResponse
{
    public OrderResponse(Guid correlationId) : base(correlationId) { }

    public OrderResponse() { }

    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public PaymentDto? Payment { get; set; }
    /// <summary>Outcome of the action just requested (Succeeded, AlreadyDone, Declined, Pending, OutcomeUnknown, ...).</summary>
    public string? Outcome { get; set; }
    public string? Message { get; set; }

    public static OrderResponse From(Order order, string currency, Guid correlationId, PaymentActionResult? action = null) => new(correlationId)
    {
        OrderId = order.Id,
        Status = order.Status.ToString(),
        OrderDate = order.OrderDate,
        Total = order.Total(),
        Currency = order.Payment?.Currency ?? currency,
        FulfilledAt = order.FulfilledAt,
        CancelledAt = order.CancelledAt,
        Items = order.OrderItems.Select(i => new OrderItemDto
        {
            CatalogItemId = i.ItemOrdered.CatalogItemId,
            ProductName = i.ItemOrdered.ProductName,
            UnitPrice = i.UnitPrice,
            Units = i.Units,
        }).ToList(),
        Payment = order.Payment is null ? null : PaymentDto.From(order.Payment),
        Outcome = action?.Outcome.ToString(),
        Message = action?.Message,
    };
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }

    public MyOrdersResponse() { }

    public List<OrderResponse> Orders { get; set; } = new();
}

/// <summary>Card details as sent by the caller. Never logged: <see cref="ToString"/> is redacted.</summary>
public class CardInput
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput { redacted }";

    public CardDetails ToCardDetails()
    {
        if (string.IsNullOrWhiteSpace(Number) || string.IsNullOrWhiteSpace(Expiry) || string.IsNullOrWhiteSpace(SecurityCode))
            throw new PaymentValidationException("card.number, card.expiry (YYYY-MM) and card.securityCode are required.");
        return new CardDetails
        {
            Number = Number.Replace(" ", string.Empty).Replace("-", string.Empty),
            Expiry = Expiry.Trim(),
            SecurityCode = SecurityCode.Trim(),
            Name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim(),
            BillingAddress = BillingAddress is null ? null : new ApplicationCore.Payments.BillingAddress(
                BillingAddress.AddressLine1, BillingAddress.AddressLine2, BillingAddress.City, BillingAddress.State,
                BillingAddress.PostalCode, (BillingAddress.CountryCode ?? string.Empty).Trim().ToUpperInvariant()),
        };
    }
}

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Two-letter ISO country code, e.g. US.</summary>
    public string? CountryCode { get; set; }
}
