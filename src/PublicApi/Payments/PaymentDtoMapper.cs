using System;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class ShippingAddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundDto
{
    public int Id { get; set; }
    public int RefundRecordId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class OrderDto
{
    public int OrderId { get; set; }
    public int Id { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool IsFulfilled { get; set; }
    public DateTimeOffset? PaymentAuthorizedAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public bool AuthorizationReauthorized { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public ShippingAddressDto? ShipToAddress { get; set; }
    public System.Collections.Generic.List<OrderItemDto> Items { get; set; } = new();
    public System.Collections.Generic.List<RefundDto> Refunds { get; set; } = new();
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public int Id { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public string MaskedCard { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public static class PaymentDtoMapper
{
    public static OrderDto ToDto(Order order)
    {
        var status = order.PaymentStatus.ToString();
        var orderStatus = order.CancelledAt.HasValue
            ? "Cancelled"
            : order.IsFulfilled
                ? "Fulfilled"
                : status;

        return new OrderDto
        {
            OrderId = order.Id,
            Id = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            Currency = order.Currency ?? string.Empty,
            PaymentStatus = status,
            Status = orderStatus,
            IsFulfilled = order.IsFulfilled,
            PaymentAuthorizedAt = order.PaymentAuthorizedAt,
            FulfilledAt = order.FulfilledAt,
            CapturedAt = order.CapturedAt,
            CancelledAt = order.CancelledAt,
            PayPalOrderId = order.PayPalOrderId,
            InvoiceId = order.InvoiceId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizationReauthorized = order.AuthorizationReauthorized,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = order.RefundableAmount,
            PaymentMethodId = order.PaymentMethodId,
            CardBrand = order.CardBrand,
            CardLast4 = order.CardLast4,
            ShipToAddress = new ShippingAddressDto
            {
                Street = order.ShipToAddress?.Street ?? string.Empty,
                City = order.ShipToAddress?.City ?? string.Empty,
                State = order.ShipToAddress?.State ?? string.Empty,
                Country = order.ShipToAddress?.Country ?? string.Empty,
                ZipCode = order.ShipToAddress?.ZipCode ?? string.Empty
            },
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered?.CatalogItemId ?? 0,
                ProductName = i.ItemOrdered?.ProductName ?? string.Empty,
                PictureUri = i.ItemOrdered?.PictureUri ?? string.Empty,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            Refunds = order.Refunds.OrderBy(r => r.CreatedAt).Select(ToDto).ToList()
        };
    }

    public static RefundDto ToDto(PaymentRefund refund)
    {
        return new RefundDto
        {
            Id = refund.Id,
            RefundRecordId = refund.Id,
            RefundId = refund.PayPalRefundId,
            PayPalRefundId = refund.PayPalRefundId,
            IdempotencyKey = refund.IdempotencyKey,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            CreatedAt = refund.CreatedAt,
            UpdatedAt = refund.UpdatedAt
        };
    }

    public static PaymentMethodDto ToDto(PaymentMethod paymentMethod)
    {
        var last4 = paymentMethod.Last4 ?? string.Empty;
        return new PaymentMethodDto
        {
            PaymentMethodId = paymentMethod.Id,
            Id = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? "CARD",
            Last4 = last4,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName ?? string.Empty,
            MaskedCard = $"**** **** **** {last4}",
            CreatedAt = paymentMethod.CreatedAt
        };
    }
}
