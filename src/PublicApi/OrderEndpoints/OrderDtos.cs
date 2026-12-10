using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderDto
{
    public int OrderId { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
    public ShippingAddressDto? ShippingAddress { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public PaymentDto? Payment { get; set; }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class ShippingAddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PaymentDto
{
    public string Provider { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public int? PaymentMethodId { get; set; }
    public CardSummaryDto? Card { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public AuthorizationDto? Authorization { get; set; }
    public CaptureDto? Capture { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class CardSummaryDto
{
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
}

public class AuthorizationDto
{
    public string? AuthorizationId { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? OriginalCreatedAt { get; set; }
    public DateTimeOffset? ReauthorizedAt { get; set; }
}

public class CaptureDto
{
    public string? CaptureId { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class RefundDto
{
    public string RefundId { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public string? StatusReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class OrderDtoMapper
{
    public static OrderDto ToDto(this Order order, string currency)
    {
        var address = order.ShipToAddress;
        var hasAddress = address is not null && !string.IsNullOrEmpty(address.Street + address.City + address.Country + address.ZipCode);
        return new OrderDto
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.Payment?.Currency ?? currency,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
            }).ToList(),
            ShippingAddress = hasAddress
                ? new ShippingAddressDto
                {
                    Street = address!.Street,
                    City = address.City,
                    State = address.State,
                    Country = address.Country,
                    ZipCode = address.ZipCode,
                }
                : null,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Payment = order.Payment?.ToDto(),
        };
    }

    public static PaymentDto ToDto(this OrderPayment p) => new()
    {
        Provider = p.Provider,
        Status = p.Status.ToString(),
        Amount = p.Amount,
        Currency = p.Currency,
        PaymentMethodId = p.SavedPaymentMethodId,
        Card = p.CardBrand is null && p.CardLastDigits is null ? null : new CardSummaryDto { Brand = p.CardBrand, LastDigits = p.CardLastDigits },
        PayPalOrderId = p.ProviderOrderId,
        InvoiceId = p.InvoiceId,
        Authorization = p.AuthorizationId is null ? null : new AuthorizationDto
        {
            AuthorizationId = p.AuthorizationId,
            Status = p.AuthorizationStatus,
            CreatedAt = p.AuthorizedAt,
            ExpiresAt = p.AuthorizationExpiresAt,
            OriginalCreatedAt = p.OriginalAuthorizedAt,
            ReauthorizedAt = p.ReauthorizedAt,
        },
        Capture = p.CaptureId is null ? null : new CaptureDto
        {
            CaptureId = p.CaptureId,
            Status = p.CaptureStatus,
            Amount = p.CapturedAmount,
            PayPalFee = p.ProviderFee,
            NetAmount = p.NetAmount,
            CapturedAt = p.CapturedAt,
        },
        Refunds = p.Refunds.OrderBy(r => r.CreatedAt).Select(r => r.ToDto()).ToList(),
        RefundedAmount = p.RefundedAmount,
        RefundableAmount = p.RefundableAmount,
        VoidedAt = p.VoidedAt,
        FailureReason = p.FailureReason,
        UpdatedAt = p.UpdatedAt,
    };

    public static RefundDto ToDto(this PaymentRefund r) => new()
    {
        RefundId = r.ProviderRefundId,
        Status = r.ProviderStatus,
        Amount = r.Amount,
        Currency = r.Currency,
        StatusReason = r.StatusReason,
        CreatedAt = r.CreatedAt,
    };
}
